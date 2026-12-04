#ifndef PIXEL_RENDER_ADDITIONAL_LIGHTS_INCLUDED
#define PIXEL_RENDER_ADDITIONAL_LIGHTS_INCLUDED

// Дополнительные источники URP (точечные, прожекторы) для шейдеров PixelRender: диффуз с обёрткой (_Wrap), как у
// солнца, без теней. Работает в Forward и Forward+ (кластеры: _CLUSTER_LIGHT_LOOP). В проход нужны:
//   #pragma multi_compile _ _ADDITIONAL_LIGHTS_VERTEX _ADDITIONAL_LIGHTS
//   #pragma multi_compile _ _CLUSTER_LIGHT_LOOP
// и Lighting.hlsl до этого файла. screenUv — нормализованные экранные координаты точки (для кластеров);
// в вершинном шейдере — PixelScreenUv(positionWS).

float2 PixelScreenUv(float3 positionWS)
{
    float4 positionCS = TransformWorldToHClip(positionWS);
    float2 ndc = positionCS.xy / max(positionCS.w, 1e-5);
    // Как SV_Position во фрагменте (на D3D ось Y экрана вниз), затем то же, что GetNormalizedScreenSpaceUV.
    float2 uv = ndc * 0.5 + 0.5;
    #if UNITY_UV_STARTS_AT_TOP
        uv.y = 1.0 - uv.y;
    #endif
    TransformNormalizedScreenUV(uv);
    return uv;
}

half3 PixelAdditionalLights(float3 positionWS, half3 normalWS, float2 screenUv, half wrap)
{
    half3 sum = 0;
#if defined(_ADDITIONAL_LIGHTS) || defined(_ADDITIONAL_LIGHTS_VERTEX)
    InputData inputData = (InputData)0;
    inputData.positionWS = positionWS;
    inputData.normalizedScreenSpaceUV = screenUv;
    uint lightCount = GetAdditionalLightsCount();
    LIGHT_LOOP_BEGIN(lightCount)
        Light light = GetAdditionalLight(lightIndex, positionWS);
        half ndotl = saturate((dot(normalWS, light.direction) + wrap) / (1.0h + wrap));
        sum += light.color * (light.distanceAttenuation * ndotl);
    LIGHT_LOOP_END
#endif
    return sum;
}

#endif
