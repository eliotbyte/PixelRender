#ifndef PIXEL_RENDER_MIPS_INCLUDED
#define PIXEL_RENDER_MIPS_INCLUDED

// Пиксельные мипы: уровень мипа выбирается по каскадам расстояния (компонент PixelMipCascades на камере), а не по
// плотности текселей конкретной текстуры. Каскад задаёт целевую плотность в мире (текселей на метр) = опорная плотность ×
// детализация каскада. Поверхность берёт самый детальный мип, чья плотность не выше чем вдвое больше целевой, — дальние дом, террейн,
// машина выглядят одинаково «крупно», какой бы ни была плотность их текстур вблизи.
// Сами мипы — запечённые (PixelMipBaker): каждый тексель — один из настоящих пикселей исходника, без размытия.
// Без компонента (x = 0) шейдеры работают по-старому — пропуском текселей.

#define PIXEL_MIP_MAX_CASCADES 8

float4 _PixelMipParams;    // x — включено, y — опорная плотность (текселей/м), z — не мельче экрана (0/1), w — число каскадов
float4 _PixelMipParams2;   // x — сдвиг уровня, y — отладка (0 — нет, 1 — уровни, 2 — каскады), z — режим Screen (1), w — клетка в мире на 1 м
float _PixelMipCascadeEnd[PIXEL_MIP_MAX_CASCADES];      // дальняя граница каскада, м
float _PixelMipCascadeDetail[PIXEL_MIP_MAX_CASCADES];   // World Density: доля опорной плотности; Screen: текселей на клетку

bool PixelMipsEnabled() { return _PixelMipParams.x > 0.5; }

// Плотность текселей поверхности в мире (текселей на метр, по более плотной оси текстуры).
// worldA/worldB — два смещения по поверхности в мире, uvA/uvB — те же смещения в UV, texelsPerUv — текселей на единицу UV.
// Отношение «мир/UV» постоянно на треугольнике — плотность не зависит от ракурса и не мерцает.
float PixelMipDensity(float3 worldA, float3 worldB, float2 uvA, float2 uvB, float2 texelsPerUv)
{
	float det = uvA.x * uvB.y - uvB.x * uvA.y;
	if (abs(det) < 1e-20)
		return 0.0;
	float2 cu = float2(uvB.y, -uvA.y) / det;   // a·uvA + b·uvB = (1, 0)
	float2 cv = float2(-uvB.x, uvA.x) / det;   // a·uvA + b·uvB = (0, 1)
	float3 worldPerU = worldA * cu.x + worldB * cu.y;
	float3 worldPerV = worldA * cv.x + worldB * cv.y;
	return max(texelsPerUv.x / max(length(worldPerU), 1e-8), texelsPerUv.y / max(length(worldPerV), 1e-8));
}

struct PixelMip
{
	float level;     // уровень мипа (целый)
	float cascade;   // номер каскада
};

// distance — расстояние от камеры до точки (м); density — плотность поверхности (PixelMipDensity);
// cellTexels — сколько текселей уровня 0 попадает в клетку на экране; textureSize — размер уровня 0.
PixelMip PixelMipSelect(float distance, float density, float cellTexels, float2 textureSize)
{
	PixelMip result;
	int count = clamp(int(_PixelMipParams.w), 1, PIXEL_MIP_MAX_CASCADES);
	result.cascade = count - 1;

	[unroll]
	for (int i = PIXEL_MIP_MAX_CASCADES - 1; i >= 0; i--)
		if (i < count && distance <= _PixelMipCascadeEnd[i])
			result.cascade = i;

	float level;

	if (_PixelMipParams2.z > 0.5)
	{
		// Screen: текселей уровня 0 в клетке = плотность × размер клетки в мире на этом расстоянии. Берём самый крупный мип,
		// у которого в клетке не меньше заданного числа текселей. Расстояние — не глубина: не зависит от поворота камеры.
		float cellTexels0 = density * distance * _PixelMipParams2.w;
		float wanted = _PixelMipCascadeDetail[int(result.cascade)];
		level = cellTexels0 > 0.0 && wanted > 0.0 ? floor(log2(cellTexels0 / wanted) + 1e-3) : 0.0;
	}
	else
	{
		float target = _PixelMipParams.y * _PixelMipCascadeDetail[int(result.cascade)];
		// Мип крупнее — только если поверхность хотя бы вдвое плотнее целевой (не «ближайший уровень»: иначе знак с
		// 53 текс/м при цели 32 уходил на мип 1 даже вплотную).
		level = density > 0.0 && target > 0.0 ? floor(log2(density / target) + 1e-3) : 0.0;
	}

	// Не мельче экрана: в клетку не больше ~1 текселя — иначе дальние поверхности рябят.
	if (_PixelMipParams.z > 0.5 && cellTexels > 1.0)
		level = max(level, floor(log2(cellTexels)));

	float maxLevel = floor(log2(max(max(textureSize.x, textureSize.y), 1.0)));
	result.level = clamp(level + _PixelMipParams2.x, 0.0, maxLevel);
	return result;
}

// UV центра текселя на уровне level (uv — в координатах текстуры). Без запечённых мипов это тот же пропуск текселей
// (шаг 2^level) по уровню 0 — шейдер продолжает работать, просто без умного выбора пикселей.
float2 PixelMipTexelUv(float2 uv, float2 textureSize, float level)
{
	float2 size = max(floor(textureSize / exp2(level)), 1.0);
	return (floor(uv * size) + 0.5) / size;
}

// ---- Тайлящийся атлас (TextureBundle «Атлас с повтором») ----
// Элемент атласа — rect (UV атласа: xy — угол, zw — размер; приходит в UV1 вершин). Поверхность мостится внутри
// элемента: uv — UV поверхности (1 = один повтор). Элементы в атласе выровнены по степени двойки, поэтому на мипах
// тексель элемента не захватывает соседей.

float2 PixelAtlasElementSize(float4 rect, float2 atlasSize) { return max(floor(rect.zw * atlasSize + 0.5), 1.0); }   // округление: в квадах на рёбрах rect интерполирован

// Уровень без каскадов (компонента нет): шаг 2^уровень по числу текселей в клетке.
float PixelAtlasLegacyLevel(float cellTexels, float2 elementSize)
{
	float maxLevel = floor(log2(max(max(elementSize.x, elementSize.y), 1.0)));
	return clamp(floor(log2(max(cellTexels, 1.0))), 0.0, maxLevel);
}

float2 PixelAtlasTileUv(float2 uv, float4 rect, float2 atlasSize, float level)
{
	float scale = exp2(level);
	float2 element = PixelAtlasElementSize(rect, atlasSize);
	float2 sizeL = max(floor(element / scale), 1.0);
	float2 texelL = min(floor(frac(uv) * sizeL), sizeL - 1.0);
	float2 originL = floor(rect.xy * atlasSize / scale + 0.5);
	float2 atlasL = max(floor(atlasSize / scale), 1.0);
	return (originL + texelL + 0.5) / atlasL;
}

// Отладка: подкраска по уровню мипа или по каскаду.
half3 PixelMipDebug(half3 albedo, PixelMip mip)
{
	if (_PixelMipParams2.y < 0.5)
		return albedo;
	static const half3 palette[8] =
	{
		half3(0.2h, 0.45h, 1.0h), half3(0.1h, 0.85h, 0.3h), half3(1.0h, 0.9h, 0.1h), half3(1.0h, 0.5h, 0.1h),
		half3(1.0h, 0.15h, 0.15h), half3(0.85h, 0.2h, 0.9h), half3(0.5h, 0.5h, 0.5h), half3(1.0h, 1.0h, 1.0h)
	};
	int index = int(_PixelMipParams2.y > 1.5 ? mip.cascade : mip.level);
	half3 tint = palette[clamp(index, 0, 7)];
	half luminance = dot(albedo, half3(0.299h, 0.587h, 0.114h));
	return tint * (0.35h + 0.65h * luminance);
}

#endif
