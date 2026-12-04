#ifndef PIXEL_RENDER_LIGHTING_INCLUDED
#define PIXEL_RENDER_LIGHTING_INCLUDED

// Освещение шейдеров PixelRender: солнце (главный свет URP), окружение (SH), дополнительные источники URP и
// ВИРТУАЛЬНЫЕ ЛАМПЫ — данные из буфера (PixelRenderVirtualLights.cs), не Unity Light: без теней, без draw call'ов,
// сколько угодно на кадр в пределах буфера. Ими делается имитация глобального освещения (отскоки солнца, свет окон).
//
// Два режима (глобально, _PixelRenderLightingParams.x):
//   0 — попиксельно: всё считается в центре клетки (как раньше);
//   1 — по вершинам (PS1, Гуро): солнце/окружение/лампы считаются в вершинах и интерполируются по треугольнику;
//       тень солнца остаётся по клетке и гасит только солнечную часть.
// Нужен Lighting.hlsl до этого файла и прагмы из PixelRenderAdditionalLights.hlsl.

#include "PixelRenderAdditionalLights.hlsl"

// x — режим (0 попиксельно, 1 по вершинам), y — мягкий радиус ламп по умолчанию (м), z — общий множитель ламп,
// w — число ламп в буфере.
float4 _PixelRenderLightingParams;

// 3 float4 на лампу:
//   [0] xyz — позиция, w — радиус действия (м);
//   [1] rgb — цвет × сила (линейный), w — мягкий радиус (м; 0 — по умолчанию); w < 0 — затухание по обратному
//       квадрату (прямой свет ламп и окон) с мягким радиусом |w|, иначе мягкое (1 − d/R)² (отскоки);
//   [2] xyz — ось лепестка излучения, w — степень лепестка (0 — во все стороны, 1 — Ламберт, больше — уже).
StructuredBuffer<float4> _PixelRenderVirtualLights;

// Отладка: 1 — только виртуальные лампы (без солнца, окружения и источников URP; × альбедо).
float _PixelRenderLightingDebug;

struct PixelLighting
{
	half3 sun;    // главный свет × N·L (без тени)
	half3 rest;   // окружение + дополнительные источники URP + виртуальные лампы
};

bool PixelVertexLighting() { return _PixelRenderLightingParams.x > 0.5; }

// Нормаль вершины для освещения: нулевая (бывает у вырожденных/лишних вершин после RecalculateNormals) дала бы NaN —
// и всё освещение треугольников с этой вершиной в режиме «по вершинам» обнулялось бы (клинья на подъезде).
half3 PixelSafeNormal(float3 normalWS)
{
	return dot(normalWS, normalWS) > 1e-10 ? (half3)normalize(normalWS) : half3(0.0h, 1.0h, 0.0h);
}

// Сумма виртуальных ламп в точке. Затухание (1 − d/R)², косинус «мягкой сферы» (n·Δ + r) / (|Δ| + r): вдали —
// обычный N·L, вблизи пятно растекается на ~r (как VPL в UPGEN). Лепесток — излучение лампы в сторону точки.
half3 PixelVirtualLights(float3 positionWS, half3 normalWS)
{
	float3 sum = 0.0;
	int count = (int)_PixelRenderLightingParams.w;
	float defaultSoft = max(_PixelRenderLightingParams.y, 1e-3);

	[loop]
	for (int i = 0; i < count; i++)
	{
		float4 positionRange = _PixelRenderVirtualLights[i * 3];
		float3 delta = positionRange.xyz - positionWS;
		float distanceSq = dot(delta, delta);

		if (distanceSq >= positionRange.w * positionRange.w)
			continue;

		float4 color = _PixelRenderVirtualLights[i * 3 + 1];
		float4 axis = _PixelRenderVirtualLights[i * 3 + 2];
		float dist = sqrt(max(distanceSq, 1e-6));
		float soft = color.w != 0.0 ? abs(color.w) : defaultSoft;
		float attenuation;
		if (color.w < 0.0)
		{
			// Как у источника света: I / (d² + r²), к радиусу действия плавно гаснет.
			float window = saturate(1.0 - distanceSq / (positionRange.w * positionRange.w));
			attenuation = window * window / (distanceSq + soft * soft);
		}
		else
		{
			attenuation = saturate(1.0 - dist / positionRange.w);
			attenuation *= attenuation;
		}
		float cosine = saturate((dot(normalWS, delta) + soft) / (dist + soft));
		float lobe = 1.0;

		if (axis.w > 0.0)
			lobe = pow(saturate(dot(axis.xyz, -delta / dist)), axis.w);

		sum += color.rgb * (attenuation * cosine * lobe);
	}

	return (half3)(sum * _PixelRenderLightingParams.z);
}

// Всё освещение точки, кроме тени солнца. screenUv — для кластеров Forward+ (в вершине — PixelScreenUv).
PixelLighting PixelLightingAt(float3 positionWS, half3 normalWS, float2 screenUv, half wrap, half ambientStrength)
{
	PixelLighting result;
	Light light = GetMainLight();
	half ndotl = saturate((dot(normalWS, light.direction) + wrap) / (1.0h + wrap));
	result.sun = light.color * ndotl;
	result.rest = SampleSH(normalWS) * ambientStrength + PixelAdditionalLights(positionWS, normalWS, screenUv, wrap) +
		PixelVirtualLights(positionWS, normalWS);
	if (_PixelRenderLightingDebug > 0.5)
	{
		// 1 — виртуальные лампы, 2 — солнце, 3 — окружение (SH), 4 — источники URP.
		int channel = (int)round(_PixelRenderLightingDebug);
		half3 sun = result.sun;
		result.sun = 0.0;
		result.rest = channel == 1 ? PixelVirtualLights(positionWS, normalWS)
			: channel == 2 ? sun
			: channel == 3 ? SampleSH(normalWS) * ambientStrength
			: PixelAdditionalLights(positionWS, normalWS, screenUv, wrap);
	}
	return result;
}

// Тень солнца в точке — для режима «по вершинам»: карта теней читается в вершине (SampleCmpLevelZero работает в любой
// стадии), тень интерполируется по треугольнику вместе со светом — размытые «вершинные» тени, как в PS1-играх с
// запечённым светом. Точка сдвинута по нормали и к солнцу, чтобы вершины на самой отбрасывающей тень грани не темнели.
half PixelShadowAt(float3 positionWS, float3 normalWS)
{
#if defined(_MAIN_LIGHT_SHADOWS) || defined(_MAIN_LIGHT_SHADOWS_CASCADE)
	float3 p = positionWS + normalWS * 0.2 + _MainLightPosition.xyz * 0.1;
	float4 coord = TransformWorldToShadowCoord(p);
	ShadowSamplingData data = GetMainLightShadowSamplingData();
	half4 params = GetMainLightShadowParams();
	half attenuation = SampleShadowmap(TEXTURE2D_ARGS(_MainLightShadowmapTexture, sampler_LinearClampCompare), coord, data, params, false);
	// Дальше дальности теней — без тени (как у URP), с плавным переходом.
	float3 camToPixel = positionWS - _WorldSpaceCameraPos;
	half fade = GetMainLightShadowFade(positionWS);
	return lerp(attenuation, 1.0h, fade);
#else
	return 1.0h;
#endif
}

half3 PixelLightingCombine(PixelLighting lighting, half shadow)
{
	return max(lighting.sun, 0.0h) * shadow + max(lighting.rest, 0.0h);
}

#endif
