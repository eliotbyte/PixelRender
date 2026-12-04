Shader "EliotByte/PixelRender/Edges"
{
	// Квады на клетках, которые режут рёбра полигонов (список клеток — PixelRenderEdgeCells.compute). Квад — целая клетка
	// на плоскости треугольника, в котором лежит её центр; цвет — как у источника в центре клетки. Закрывает разрез
	// по ребру; остальное рисует сборка. Свойства — как у материала террейна (копируются из него).
	Properties
	{
		_Layer0 ("Layer 0", 2D) = "white" {}
		_Layer1 ("Layer 1", 2D) = "white" {}
		_Layer2 ("Layer 2", 2D) = "white" {}
		_Layer3 ("Layer 3", 2D) = "white" {}
		_LayerTiling ("Layer Tiling", Float) = 16.0
		_LayerSharpness ("Layer Blend Sharpness", Range(1, 16)) = 4.0
		_LayerNoise ("Layer Blend Noise", Range(0, 1)) = 1.0
		_LayerSkip ("Texel Skip Scale", Range(0, 2)) = 1.0
		_LayerMaxStep ("Texel Skip Max Step", Range(1, 32)) = 16.0
		[ToggleUI] _Layers ("Texture Layers (off — checker)", Float) = 1.0
		[ToggleUI] _AtlasTiles ("Atlas Tiles", Float) = 0.0
		[ToggleUI] _AtlasLayers ("Atlas Layers (слои — прямоугольники атласа _LayerRect0..3)", Float) = 0.0
		_LayerRect0 ("Layer 0 Rect (атлас)", Vector) = (0, 0, 1, 1)
		_LayerRect1 ("Layer 1 Rect (атлас)", Vector) = (0, 0, 1, 1)
		_LayerRect2 ("Layer 2 Rect (атлас)", Vector) = (0, 0, 1, 1)
		_LayerRect3 ("Layer 3 Rect (атлас)", Vector) = (0, 0, 1, 1)
		_ColorA ("Checker Color A", Color) = (0.95, 0.95, 0.95, 1)
		_ColorB ("Checker Color B", Color) = (0.08, 0.08, 0.08, 1)
		_Checks ("Checker Cells Per UV (xy)", Vector) = (8, 8, 0, 0)
		[ToggleUI] _VertexTint ("Vertex Tint (копируется с материала объекта)", Float) = 0.0
		[ToggleUI] _Lit ("Enable Lighting", Float) = 1.0
		_AmbientStrength ("Ambient Strength", Range(0, 2)) = 1.0
		_ShadowStrength ("Shadow Strength", Range(0, 1)) = 0.65
		_Wrap ("Light Wrap", Range(0, 1)) = 0.25
		_PixelRenderOverlay ("Overlay Level", Range(0, 3)) = 0
		_EmissionMap ("Emission Mask (G)", 2D) = "black" {}
		_EmissionDark ("Emission: dark parts", Color) = (1.0, 0.38, 0.06, 1)
		_EmissionBright ("Emission: bright parts", Color) = (1.0, 0.93, 0.5, 1)
		_EmissionRange ("Emission: texture brightness range", Vector) = (0.03, 0.2, 0, 0)
		_EmissionIntensity ("Emission Intensity", Range(0, 4)) = 1.4
	}

	SubShader
	{
		Tags { "RenderType" = "Opaque" "RenderPipeline" = "UniversalPipeline" "Queue" = "Geometry-1" }

		Pass
		{
			Name "Edges"
			Tags { "LightMode" = "UniversalForward" }
			ZWrite On
			ZTest LEqual
			Cull Off

			// Квады рисуются раньше сборки и помечают свои пиксели: сборка туда не рисует (иначе на почти скользящей
			// поверхности ближняя часть клетки ближе центра квада и сборка срезает квад по z-буферу).
			Stencil
			{
				Ref 64
				WriteMask 64
				Comp Always
				Pass Replace
			}

			HLSLPROGRAM
			#pragma vertex Vert
			#pragma fragment Frag
			#pragma target 4.5
			#pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
			#pragma multi_compile_fog
			#pragma multi_compile _ _ADDITIONAL_LIGHTS_VERTEX _ADDITIONAL_LIGHTS
			#pragma multi_compile _ _CLUSTER_LIGHT_LOOP

			#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
			#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
			#include "../PixelRenderTiles.hlsl"
			#include "../PixelRenderMips.hlsl"
			#include "../PixelRenderLighting.hlsl"

			CBUFFER_START(UnityPerMaterial)
				float _VertexTint;
				float _LayerTiling;
				float _LayerSharpness;
				float _LayerNoise;
				float _LayerSkip;
				float _LayerMaxStep;
				float _Lit;
				float _AmbientStrength;
				float _ShadowStrength;
				float _Wrap;
				float4 _Layer0_TexelSize;
				float _Layers;
				float _AtlasTiles;
				float _AtlasLayers;
				float4 _LayerRect0;
				float4 _LayerRect1;
				float4 _LayerRect2;
				float4 _LayerRect3;
				half4 _ColorA;
				half4 _ColorB;
				float4 _Checks;
				float _EdgeObject;   // номер объекта, чьи квады рисует этот материал
				float _PixelRenderOverlay;   // уровень наложения объекта (копируется из его материала)
				half4 _EmissionDark;
				half4 _EmissionBright;
				float4 _EmissionRange;
				half _EmissionIntensity;
			CBUFFER_END

			// Свечение — как в источнике (PixelRenderSource.shader, режим Atlas Tiles).
			TEXTURE2D(_EmissionMap);
			float _PixelRenderEmission;

			half3 PixelEmission(half3 color, half3 albedo, half mask)
			{
				half k = saturate(mask * _PixelRenderEmission);
				if (k <= 0.0h)
					return color;
				half lum = dot(albedo, half3(0.299h, 0.587h, 0.114h));
				half t = saturate((lum - _EmissionRange.x) / max(_EmissionRange.y - _EmissionRange.x, 1e-3h));
				t = t * t * (3.0h - 2.0h * t);
				return lerp(color, lerp(_EmissionDark.rgb, _EmissionBright.rgb, t) * _EmissionIntensity, k);
			}

			TEXTURE2D(_Layer0);
			TEXTURE2D(_Layer1);
			TEXTURE2D(_Layer2);
			TEXTURE2D(_Layer3);
			SAMPLER(sampler_point_repeat);

			struct EdgeCell
			{
				float3 center;
				float3 normal;
				float2 cell;
				float2 uv;
				float4 weights;
				float tile;
				float triangleIndex;
				float2 uvU;
				float2 uvV;
				float objectIndex;
				float3 padding;
			};

			StructuredBuffer<EdgeCell> _PixelRenderEdgeCells;

			// Треугольники пиксельных объектов (как в PixelRenderEdgeCells.compute) — для освещения по вершинам: квад берёт
			// освещение вершин своего треугольника и интерполирует его в центр клетки, как растеризация источника.
			struct PixelTriangle
			{
				float3 p0, p1, p2;
				float2 uv0, uv1, uv2;
				float4 w0, w1, w2;
				float tile;
				float objectIndex;
				float3 n0, n1, n2;
				float3 color0;
			};

			StructuredBuffer<PixelTriangle> _PixelRenderTriangles;

			float3 TriangleBarycentric(PixelTriangle tri, float3 p)
			{
				float3 e0 = tri.p1 - tri.p0, e1 = tri.p2 - tri.p0, e2 = p - tri.p0;
				float d00 = dot(e0, e0), d01 = dot(e0, e1), d11 = dot(e1, e1), d20 = dot(e2, e0), d21 = dot(e2, e1);
				float denom = d00 * d11 - d01 * d01;
				if (abs(denom) < 1e-20)
					return float3(1.0, 0.0, 0.0);
				float v = (d11 * d20 - d01 * d21) / denom;
				float w = (d00 * d21 - d01 * d20) / denom;
				return float3(1.0 - v - w, v, w);
			}

			PixelLighting VertexLightingAt(float triangleIndex, float3 center)
			{
				PixelTriangle tri = _PixelRenderTriangles[uint(triangleIndex)];
				float3 b = TriangleBarycentric(tri, center);
				PixelLighting l0 = PixelLightingAt(tri.p0, PixelSafeNormal(tri.n0), PixelScreenUv(tri.p0), _Wrap, _AmbientStrength);
				PixelLighting l1 = PixelLightingAt(tri.p1, PixelSafeNormal(tri.n1), PixelScreenUv(tri.p1), _Wrap, _AmbientStrength);
				PixelLighting l2 = PixelLightingAt(tri.p2, PixelSafeNormal(tri.n2), PixelScreenUv(tri.p2), _Wrap, _AmbientStrength);
				// Тень по вершинам — как в источнике (PixelRenderSource.shader, Vert).
				l0.sun *= lerp(1.0, PixelShadowAt(tri.p0, PixelSafeNormal(tri.n0)), _ShadowStrength);
				l1.sun *= lerp(1.0, PixelShadowAt(tri.p1, PixelSafeNormal(tri.n1)), _ShadowStrength);
				l2.sun *= lerp(1.0, PixelShadowAt(tri.p2, PixelSafeNormal(tri.n2)), _ShadowStrength);
				PixelLighting result;
				result.sun = l0.sun * b.x + l1.sun * b.y + l2.sun * b.z;
				result.rest = l0.rest * b.x + l1.rest * b.y + l2.rest * b.z;
				return result;
			}
			ByteAddressBuffer _PixelRenderEdgeCount;
			TEXTURE2D_FLOAT(_PixelRenderSource);
			float _PixelRenderDebugFaces;
			float _PixelRenderEdgeDebugObject;   // отладка: квад цветом своего объекта
			float4 _PixelRenderResolveParams;   // z — отладка (3 — номера клеток, 5 — откуда цвет: квад — голубой)
			float4 _PixelRenderCameraPosition;   // игровая камера (квады рисует только она)
			float4 _PixelRenderEdgeParams;      // x — запас квада (доля клетки), y — сдвиг к камере (доля расстояния), z — вместимость
			float _PixelRenderEdgeAblate;       // отладка (PixelStabilityProbe ablate=): биты — пропустить проверку 1 — глубина центра, 2 — уровень, 4 — отсечение в пикселе, 8 — предел углов
			bool Ablate(int bit) { return (int(_PixelRenderEdgeAblate) & bit) != 0; }

			struct Varyings
			{
				float4 positionCS : SV_POSITION;
				nointerpolation float4 color : COLOR;
				float4 screen : TEXCOORD0;            // клип для пикселя источника
				nointerpolation float nearest : TEXCOORD1;   // ближайшая глубина клетки (углы на плоскости треугольника)
			};

			half LayerLuminance(half3 c) { return dot(c, half3(0.299h, 0.587h, 0.114h)); }


			// level — уровень мипа (пиксельные мипы, PixelRenderMips.hlsl); 0 — исходная текстура.
			half3 LayerAlbedo(float2 uv, float4 weights, float level)
			{
				uv /= max(_LayerTiling, 1e-4);
				half3 c0 = SAMPLE_TEXTURE2D_LOD(_Layer0, sampler_point_repeat, uv, level).rgb;
				half3 c1 = SAMPLE_TEXTURE2D_LOD(_Layer1, sampler_point_repeat, uv, level).rgb;
				half3 c2 = SAMPLE_TEXTURE2D_LOD(_Layer2, sampler_point_repeat, uv, level).rgb;
				half3 c3 = SAMPLE_TEXTURE2D_LOD(_Layer3, sampler_point_repeat, uv, level).rgb;

				float4 w = saturate(weights);
				w = dot(w, float4(1, 1, 1, 1)) < 1e-3 ? float4(1, 0, 0, 0) : w;
				float4 lum = float4(LayerLuminance(c0), LayerLuminance(c1), LayerLuminance(c2), LayerLuminance(c3));
				w *= lerp(1.0, saturate(lum * 2.0), _LayerNoise);
				w = pow(max(w, 1e-5), _LayerSharpness);
				w /= max(dot(w, float4(1, 1, 1, 1)), 1e-5);
				return c0 * w.x + c1 * w.y + c2 * w.z + c3 * w.w;
			}

			// Слои из тайлящегося атласа: у слоя i свой прямоугольник _LayerRect{i} (пишет упаковщик бандла по привязкам),
			// текстуры слоёв — один атлас (размер — _Layer0_TexelSize). uv — UV поверхности / тайлинг (1 = повтор).
			half3 LayerAlbedoAtlas(float2 uv, float4 weights, float level)
			{
				float2 atlasSize = _Layer0_TexelSize.z > 0 ? _Layer0_TexelSize.zw : float2(64, 64);
				half3 c0 = SAMPLE_TEXTURE2D_LOD(_Layer0, sampler_point_repeat, PixelAtlasTileUv(uv, _LayerRect0, atlasSize, level), level).rgb;
				half3 c1 = SAMPLE_TEXTURE2D_LOD(_Layer1, sampler_point_repeat, PixelAtlasTileUv(uv, _LayerRect1, atlasSize, level), level).rgb;
				half3 c2 = SAMPLE_TEXTURE2D_LOD(_Layer2, sampler_point_repeat, PixelAtlasTileUv(uv, _LayerRect2, atlasSize, level), level).rgb;
				half3 c3 = SAMPLE_TEXTURE2D_LOD(_Layer3, sampler_point_repeat, PixelAtlasTileUv(uv, _LayerRect3, atlasSize, level), level).rgb;

				float4 w = saturate(weights);
				w = dot(w, float4(1, 1, 1, 1)) < 1e-3 ? float4(1, 0, 0, 0) : w;
				float4 lum = float4(LayerLuminance(c0), LayerLuminance(c1), LayerLuminance(c2), LayerLuminance(c3));
				w *= lerp(1.0, saturate(lum * 2.0), _LayerNoise);
				w = pow(max(w, 1e-5), _LayerSharpness);
				w /= max(dot(w, float4(1, 1, 1, 1)), 1e-5);
				return c0 * w.x + c1 * w.y + c2 * w.z + c3 * w.w;
			}

			// Точка клетки (offset — доля клетки) на плоскости; луч почти вдоль плоскости — глубину ограничиваем.
			float3 CellPoint(int tile, float2 cell, float2 offset, float3 center, float3 normal)
			{
				float2 ndc = (cell + offset) * max(_PixelRenderSurfaceCell, 1.0) * _PixelRenderSourceSize.zw * 2.0 - 1.0;
				float4 nearPoint = mul(_PixelRenderTileBakeInverse[tile], float4(ndc, -1.0, 1.0));
				float4 farPoint = mul(_PixelRenderTileBakeInverse[tile], float4(ndc, 1.0, 1.0));
				float3 origin = nearPoint.xyz / nearPoint.w;
				float3 direction = normalize(farPoint.xyz / farPoint.w - origin);
				float centerT = dot(center - origin, direction);
				float facing = dot(direction, normal);
				float t = abs(facing) > 1e-6 ? dot(center - origin, normal) / facing : -1.0;
				t = t > 0.0 ? clamp(t, centerT * 0.8, centerT * 1.25) : centerT;
				return origin + direction * t;
			}

			// Точная точка клетки на плоскости (как в источнике, для шага пропуска текселей).
			float3 PlanePoint(int tile, float2 cell, float2 offset, float3 center, float3 normal)
			{
				float3 hit;
				return TileRayOnPlane(tile, (cell + offset) * max(_PixelRenderSurfaceCell, 1.0), center, normal, hit) ? hit : center;
			}

			Varyings Vert(uint id : SV_VertexID)
			{
				Varyings o;
				o.positionCS = float4(0.0, 0.0, -2.0, 1.0);
				o.color = 0.0;
				o.screen = 0.0;
				o.nearest = 0.0;
				uint quad = id >> 2, corner = id & 3u;

				if (quad >= min(_PixelRenderEdgeCount.Load(0), uint(_PixelRenderEdgeParams.z)))
					return o;

				EdgeCell e = _PixelRenderEdgeCells[quad];
				int tile = int(e.tile);

				if (abs(e.objectIndex - _EdgeObject) > 0.5)
					return o;
				float3 camera = _WorldSpaceCameraPos;

				// Только игровая камера: проверки ниже сделаны по её источнику (в Scene View — мусор).
				if (distance(camera, _PixelRenderCameraPosition.xyz) > 1e-3)
					return o;

				// Только видимые клетки: треугольник смотрит на камеру, центр клетки не закрыт (в источнике в его точке —
				// не ближе самого центра).
				if (dot(e.normal, camera - e.center) <= 0.0)
					return o;

				float4 centerClip = TransformWorldToHClip(e.center);
				float centerDepth = -TransformWorldToView(e.center).z;

				if (centerClip.w <= 0.0)
					return o;

				float2 centerUv = centerClip.xy / centerClip.w * 0.5 + 0.5;
				#if UNITY_UV_STARTS_AT_TOP
				if (_ProjectionParams.x < 0.0) centerUv.y = 1.0 - centerUv.y;
				#endif
				int2 centerPixel = int2(centerUv * _PixelRenderSourceSize.xy);

				if (all(centerPixel >= 0) && all(centerPixel < int2(_PixelRenderSourceSize.xy)))
				{
					float4 centerSource = LOAD_TEXTURE2D(_PixelRenderSource, centerPixel);
					float sourceDepth = centerSource.a;

					// В точке центра видна именно эта поверхность (не ближе — закрыта, не дальше — центр за краем).
					if (!Ablate(1) && (sourceDepth <= 0.0 || abs(sourceDepth - centerDepth) > centerDepth * 0.01 + 0.03))
						return o;

					// …и там поверхность ровно своего уровня наложения (не выше (окно на стене, дорога над террейном, подъезд над
					// скатом; см. EncodeTileLevel): по глубине их не отличить, квад нижней поверхности рисовался поверх.
					int centerTile, centerLevel;
					DecodeTileLevel(f16tof32(asuint(centerSource.g) & 0xFFFFu), centerTile, centerLevel);
					// Уровень ниже своего — тоже не своя поверхность: например, рукав подъезда утоплен под террейн на
					// несколько см (в пределах допуска глубины), видна трава, а квад рукава рисовался поверх неё.
					if (!Ablate(2) && centerLevel != int(round(_PixelRenderOverlay)))
						return o;
				}

				// Угол квада — на луче камеры запекания через угол клетки, на глубине центра клетки (квад параллелен экрану):
				// на вогнутом изломе квад на плоскости треугольника уходил бы под соседнюю грань и срезался по диагонали.
				// Чуть ближе к камере, чем центр — ложится поверх своей клетки; настоящий ближний склон его закрывает.
				// Все 4 угла считаются в каждой вершине: если хоть один уходит дальше пары клеток от центра на экране
				// (луч запекания почти поперёк взгляда — точка улетает) или за камеру — квад отбрасывается целиком.
				float pad = _PixelRenderEdgeParams.x;
				float3 forward = -UNITY_MATRIX_V[2].xyz;
				float targetDepth = centerDepth * (1.0 - _PixelRenderEdgeParams.y);
				float2 centerScreen = centerClip.xy / centerClip.w * 0.5 * _PixelRenderSourceSize.xy;
				float limit = 3.0 * max(_PixelRenderSurfaceCell, 1.0);
				float4 cornerClip[4];
				float4 billboardClip = TransformWorldToHClip(camera + forward * targetDepth);
				float billboardNdcZ = billboardClip.z / billboardClip.w;

				[unroll]
				for (uint k = 0; k < 4; k++)
				{
					float2 offset = float2(k & 1u, k >> 1) * (1.0 + 2.0 * pad) - pad;
					float2 ndc = (e.cell + offset) * max(_PixelRenderSurfaceCell, 1.0) * _PixelRenderSourceSize.zw * 2.0 - 1.0;
					float4 nearPoint = mul(_PixelRenderTileBakeInverse[tile], float4(ndc, -1.0, 1.0));
					float4 farPoint = mul(_PixelRenderTileBakeInverse[tile], float4(ndc, 1.0, 1.0));
					float3 rayOrigin = nearPoint.xyz / nearPoint.w;
					float3 rayDirection = normalize(farPoint.xyz / farPoint.w - rayOrigin);
					float along = dot(rayDirection, forward);

					if (along <= 0.05)
						return o;

					float t = (targetDepth - dot(rayOrigin - camera, forward)) / along;

					if (t <= 0.0)
						return o;

					if (_PixelRenderEdgeParams.w > 0.5)
					{
						// Угол на плоскости треугольника — та же клетка, что у сборки (луч запекания ∩ плоскость), иначе в
						// движении край квада расходится с клеткой сборки и полоса по краю мигает цветом соседней грани.
						// Глубина — постоянная, как у билборда: на вогнутом изломе квад не уходит под соседнюю грань.
						cornerClip[k] = TransformWorldToHClip(CellPoint(tile, e.cell, offset, e.center, e.normal));
						cornerClip[k].z = billboardNdcZ * cornerClip[k].w;
					}
					else
						cornerClip[k] = TransformWorldToHClip(rayOrigin + rayDirection * t);

					if (cornerClip[k].w <= 0.0 || !Ablate(8) && length(cornerClip[k].xy / cornerClip[k].w * 0.5 * _PixelRenderSourceSize.xy - centerScreen) > limit)
						return o;
				}

				o.positionCS = cornerClip[corner];
				o.screen = o.positionCS;

				// Ближайшая точка клетки на поверхности: углы клетки на плоскости треугольника.
				float nearest = centerDepth;

				[unroll]
				for (uint c = 0; c < 4; c++)
				{
					float3 q = CellPoint(tile, e.cell, float2(c & 1u, c >> 1), e.center, e.normal);
					nearest = min(nearest, -TransformWorldToView(q).z);
				}

				o.nearest = nearest;

				// Цвет — как у источника в центре клетки: текстура с пропуском текселей по размеру клетки (или шахматка —
				// большинство из 4×4 точек клетки), свет, туман. Шаг UV поперёк клетки — из треугольника (uvU, uvV).
				half3 color;
				half emission = 0.0h;

				if (_Layers > 0.5 && _AtlasTiles > 0.5)
				{
					// Тайлящийся атлас — как в источнике: элемент — веса (UV1 = rect).
					float4 rect = e.weights;
					float2 atlasSize = _Layer0_TexelSize.z > 0 ? _Layer0_TexelSize.zw : float2(64, 64);
					float2 elementSize = PixelAtlasElementSize(rect, atlasSize);
					float tiling = max(_LayerTiling, 1e-4);
					float2 elementTexelsPerUv = elementSize / tiling;
					float2 elementCell = max(abs(e.uvU), abs(e.uvV)) * elementTexelsPerUv;
					PixelMip mip;
					mip.cascade = 0;
					mip.level = PixelAtlasLegacyLevel(max(elementCell.x, elementCell.y) * max(_LayerSkip, 1.0), elementSize);
					if (PixelMipsEnabled())
					{
						float3 edgeU = PlanePoint(tile, e.cell, float2(1.0, 0.5), e.center, e.normal) - PlanePoint(tile, e.cell, float2(0.0, 0.5), e.center, e.normal);
						float3 edgeV = PlanePoint(tile, e.cell, float2(0.5, 1.0), e.center, e.normal) - PlanePoint(tile, e.cell, float2(0.5, 0.0), e.center, e.normal);
						float density = PixelMipDensity(edgeU, edgeV, e.uvU, e.uvV, elementTexelsPerUv);
						mip = PixelMipSelect(distance(e.center, camera), density, max(elementCell.x, elementCell.y), elementSize);
					}
					float2 tileUv = PixelAtlasTileUv(e.uv / tiling, rect, atlasSize, mip.level);
					half4 atlas = SAMPLE_TEXTURE2D_LOD(_Layer0, sampler_point_repeat, tileUv, mip.level);
					emission = SAMPLE_TEXTURE2D_LOD(_EmissionMap, sampler_point_repeat, tileUv, mip.level).g;
					if (atlas.a < 0.5)
					{
						// Вырез (перила): прозрачная клетка — квада нет (все 4 вершины уходят за отсечение).
						o.positionCS = float4(0.0, 0.0, -2.0, 1.0);
						return o;
					}
					color = PixelMipDebug(atlas.rgb, mip);
				}
				else if (_Layers > 0.5 && _AtlasLayers > 0.5)
				{
					// Слои из атласа — как в источнике (прямоугольники в материале).
					float2 atlasSize = _Layer0_TexelSize.z > 0 ? _Layer0_TexelSize.zw : float2(64, 64);
					float2 elementSize = PixelAtlasElementSize(_LayerRect0, atlasSize);
					float tiling = max(_LayerTiling, 1e-4);
					float2 elementTexelsPerUv = elementSize / tiling;
					float2 elementCell = max(abs(e.uvU), abs(e.uvV)) * elementTexelsPerUv;
					PixelMip mip;
					mip.cascade = 0;
					mip.level = PixelAtlasLegacyLevel(max(elementCell.x, elementCell.y) * max(_LayerSkip, 1.0), elementSize);
					if (PixelMipsEnabled())
					{
						float3 edgeU = PlanePoint(tile, e.cell, float2(1.0, 0.5), e.center, e.normal) - PlanePoint(tile, e.cell, float2(0.0, 0.5), e.center, e.normal);
						float3 edgeV = PlanePoint(tile, e.cell, float2(0.5, 1.0), e.center, e.normal) - PlanePoint(tile, e.cell, float2(0.5, 0.0), e.center, e.normal);
						float density = PixelMipDensity(edgeU, edgeV, e.uvU, e.uvV, elementTexelsPerUv);
						mip = PixelMipSelect(distance(e.center, camera), density, max(elementCell.x, elementCell.y), elementSize);
					}
					color = PixelMipDebug(LayerAlbedoAtlas(e.uv / tiling, e.weights, mip.level), mip);
				}
				else if (_Layers > 0.5 && PixelMipsEnabled())
				{
					// Пиксельные мипы — как в источнике: плотность из размеров клетки на плоскости треугольника.
					float2 textureSize = _Layer0_TexelSize.z > 0 ? _Layer0_TexelSize.zw : float2(64, 64);
					float tiling = max(_LayerTiling, 1e-4);
					float2 texelsPerUv = textureSize / tiling;
					float2 cellTexels = max(abs(e.uvU), abs(e.uvV)) * texelsPerUv;
					float3 edgeU = PlanePoint(tile, e.cell, float2(1.0, 0.5), e.center, e.normal) - PlanePoint(tile, e.cell, float2(0.0, 0.5), e.center, e.normal);
					float3 edgeV = PlanePoint(tile, e.cell, float2(0.5, 1.0), e.center, e.normal) - PlanePoint(tile, e.cell, float2(0.5, 0.0), e.center, e.normal);
					float density = PixelMipDensity(edgeU, edgeV, e.uvU, e.uvV, texelsPerUv);
					PixelMip mip = PixelMipSelect(distance(e.center, camera), density, max(cellTexels.x, cellTexels.y), textureSize);
					float2 mipUv = PixelMipTexelUv(e.uv / tiling, textureSize, mip.level);
					color = PixelMipDebug(LayerAlbedo(mipUv * tiling, e.weights, mip.level), mip);
				}
				else if (_Layers > 0.5)
				{
					float2 texelsPerUv = (_Layer0_TexelSize.z > 0 ? _Layer0_TexelSize.zw : float2(64, 64)) / max(_LayerTiling, 1e-4);
					float2 cellTexels = max(abs(e.uvU), abs(e.uvV)) * texelsPerUv;
					float2 skipStep = clamp(floor(cellTexels * max(_LayerSkip, 1.0)), 1.0, max(_LayerMaxStep, 16.0));
					float2 texel = floor(floor(e.uv * texelsPerUv) / skipStep) * skipStep + 0.5;
					color = LayerAlbedo(texel / texelsPerUv, e.weights, 0);
				}
				else
				{
					float2 centerTexel = e.uv * _Checks.xy;
					float darkSamples = 0.0;

					[unroll]
					for (int sy = 0; sy < 4; sy++)
					[unroll]
					for (int sx = 0; sx < 4; sx++)
					{
						float2 off = (float2(sx, sy) + 0.5) / 4.0 - 0.5;
						float2 sampleCell = floor(centerTexel + e.uvU * _Checks.xy * off.x + e.uvV * _Checks.xy * off.y);
						darkSamples += fmod(abs(sampleCell.x + sampleCell.y), 2.0);
					}

					float2 centerCell = floor(centerTexel);
					float coverage = darkSamples / 16.0;
					float dark = abs(coverage - 0.5) > 0.001 ? (coverage > 0.5 ? 1.0 : 0.0) : fmod(abs(centerCell.x + centerCell.y), 2.0);
					color = lerp(_ColorA.rgb, _ColorB.rgb, dark);
				}

				// Перекраска цветом вершины (как в источнике: цвет первой вершины треугольника, nointerpolation).
				if (_VertexTint > 0.5)
					color *= (half3)_PixelRenderTriangles[uint(e.triangleIndex)].color0;
				half3 baseAlbedo = color;
				if (_Lit > 0.5)
				{
					Light light = GetMainLight(TransformWorldToShadowCoord(e.center));
					half shadow = PixelVertexLighting() ? 1.0h : lerp(1.0h, light.shadowAttenuation, _ShadowStrength);
					PixelLighting lighting;
					if (PixelVertexLighting())
						lighting = VertexLightingAt(e.triangleIndex, e.center);
					else
						lighting = PixelLightingAt(e.center, e.normal, PixelScreenUv(e.center), _Wrap, _AmbientStrength);
					color = color * PixelLightingCombine(lighting, shadow);
				}

				color = PixelEmission(color, baseAlbedo, emission);
				color = MixFog(color, ComputeFogFactorZ0ToFar(max(-TransformWorldToView(e.center).z, 0.0)));

				if (_PixelRenderDebugFaces > 0.5)
					color = PixelFaceShade(e.normal, e.center, camera) * float3(1, 1, 1);

				o.color = float4(saturate(color), 1.0);
				if (_PixelRenderEdgeDebugObject > 0.5)
					o.color = float4(frac(e.objectIndex * 0.37 + 0.1), frac(e.objectIndex * 0.61 + 0.5), frac(e.objectIndex * 0.13 + 0.8), 1.0);

				if (_PixelRenderResolveParams.z > 4.5 || (_PixelRenderResolveParams.z > 1.5 && _PixelRenderResolveParams.z < 2.5))
					o.color = float4(1, 0, 1, 1);
				else if (_PixelRenderResolveParams.z > 2.5)
				{
					uint h = asuint(RegionOf(tile)) * 73856093u ^ uint(int(e.cell.x) + 100000) * 19349663u ^ uint(int(e.cell.y) + 100000) * 83492791u;
					h ^= h >> 13; h *= 0x5bd1e995u; h ^= h >> 15;
					o.color = float4(float((h >> 16) & 255u) / 255.0, float((h >> 8) & 255u) / 255.0, float(h & 255u) / 255.0, 1.0);
				}

				return o;
			}

			half4 Frag(Varyings input) : SV_Target
			{
				// Настоящий ближний склон (в источнике поверхность заметно ближе самой ближней точки клетки) — не закрываем.
				float2 uv = input.screen.xy / input.screen.w * 0.5 + 0.5;
				#if UNITY_UV_STARTS_AT_TOP
				if (_ProjectionParams.x < 0.0) uv.y = 1.0 - uv.y;
				#endif
				int2 pixel = clamp(int2(uv * _PixelRenderSourceSize.xy), int2(0, 0), int2(_PixelRenderSourceSize.xy) - 1);
				float sourceDepth = LOAD_TEXTURE2D(_PixelRenderSource, pixel).a;

				// Уступаем только заметно более близкой поверхности (другой склон впереди); соседняя грань того же склона на
				// выпуклом изломе тоже чуть ближе — ей не уступаем, иначе по излому проступает разрез.
				if (!Ablate(4) && sourceDepth > 0.0 && sourceDepth < input.nearest * 0.88 - 0.3)
					discard;

				return half4(input.color);
			}
			ENDHLSL
		}
	}

	FallBack Off
}
