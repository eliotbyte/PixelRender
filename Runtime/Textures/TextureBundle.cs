using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Serialization;

namespace EliotByte.PixelRender
{
	/// <summary>Как уменьшать исходник до целевого размера.</summary>
	public enum TextureResample
	{
		[InspectorName("Smart (без размытия)")] Smart = 0,
		[InspectorName("Nearest")] Nearest = 1,
		[InspectorName("Box (усреднение)")] Box = 2,
	}

	/// <summary>Цвет на выходе (как форматы текстур PlayStation 1).</summary>
	public enum TextureColorDepth
	{
		[InspectorName("24 бит (без ограничений)")] Full24 = 0,
		[InspectorName("15 бит (5:5:5, PS1 direct)")] Rgb15 = 1,
		[InspectorName("8 бит — палитра 256 (PS1 CLUT)")] Palette256 = 2,
		[InspectorName("4 бит — палитра 16 (PS1 CLUT)")] Palette16 = 3,
		[InspectorName("Палитра — своё число цветов")] PaletteCustom = 4,
	}

	public enum TextureDither
	{
		[InspectorName("Нет")] None = 0,
		[InspectorName("PS1 4×4 (упорядоченный)")] Ps1Ordered = 1,
	}

	/// <summary>Настройки «запекания» одной текстуры в стиле PS1.</summary>
	[Serializable]
	public class TextureBakeSettings
	{
		[Tooltip("Как уменьшать исходник. Smart — каждый пиксель результата — настоящий пиксель исходника " +
		         "(самый типичный в блоке или контрастная линия), без размытия.")]
		public TextureResample Resample = TextureResample.Smart;

		[Tooltip("Smart: насколько держаться за контрастные линии (швы, контуры). 0 — только самый типичный пиксель блока.")]
		[Range(0f, 1.5f)] public float Detail = 0.6f;

		[Tooltip("Глубина цвета. Палитры — своя на каждую текстуру; цвета палитры тоже 15-битные, как в CLUT на PS1.")]
		public TextureColorDepth ColorDepth = TextureColorDepth.Rgb15;

		[Tooltip("Число цветов палитры (для «Палитра — своё число цветов»).")]
		[Range(2, 256)] public int PaletteSize = 32;

		[Tooltip("Дизеринг при снижении битности. PS1 4×4 — тот самый узор с консоли.")]
		public TextureDither Dither = TextureDither.None;

		[Tooltip("Альфа — вырез (как бит прозрачности на PS1): пиксель прозрачен, если альфа ниже порога. 0 — альфы нет.")]
		[Range(0f, 1f)] public float AlphaCutoff = 0.5f;

		[Tooltip("Яркость/контраст перед квантованием (1 — без изменений).")]
		[Range(0.5f, 2f)] public float Contrast = 1f;
		[Range(-0.5f, 0.5f)] public float Brightness;
		[Range(0f, 2f)] public float Saturation = 1f;

		public int PaletteColors => ColorDepth switch
		{
			TextureColorDepth.Palette16 => 16,
			TextureColorDepth.Palette256 => 256,
			TextureColorDepth.PaletteCustom => Mathf.Clamp(PaletteSize, 2, 256),
			_ => 0,
		};

		public TextureBakeSettings Clone() => (TextureBakeSettings)MemberwiseClone();
	}

	public enum TextureBundleKind
	{
		[InspectorName("Атлас (не тайлится: окна, вывески, пропы)")] Atlas = 0,
		[InspectorName("Отдельные текстуры (тайлятся: стены, земля, дорога)")] Separate = 1,
		[InspectorName("Атлас с повтором (тайлится в шейдере: один материал на дом)")] TiledAtlas = 2,
	}

	public enum TextureSizeMode
	{
		[InspectorName("Метры × плотность бандла")] Meters = 0,
		[InspectorName("Пиксели")] Pixels = 1,
		[InspectorName("Как у исходника × масштаб")] SourceScale = 2,
	}

	/// <summary>Элемент бандла: исходник любого разрешения + настройки. Исходник не меняется.</summary>
	[Serializable]
	public class TextureBundleEntry
	{
		[Tooltip("Имя, по которому его берёт код (генератор домов и т. п.).")]
		public string Id;

		[FormerlySerializedAs("Albedo")]
		[Tooltip("Исходник цвета (RGBA, альфа — вырез). Любое разрешение — оригинал не трогается.")]
		public Texture2D Source;

		[FormerlySerializedAs("GlassMask")]
		[Tooltip("Необязательная маска (белое = 1): для проёмов — стекло, которое светится ночью. Пикселы берутся те же, что у цвета.")]
		public Texture2D Mask;

		[Tooltip("Необязательная вторая маска (белое = 1) — канал G маски атласа. Для проёмов: что светится ночью " +
		         "(стекло без переплёта), а первая маска (R) — что отражает.")]
		public Texture2D Mask2;

		public TextureSizeMode SizeMode = TextureSizeMode.Meters;
		[Tooltip("Физический размер в метрах — разрешение = размер × плотность бандла.")]
		public Vector2 SizeMeters = Vector2.one;
		public Vector2Int SizePixels = new(32, 32);
		[Range(0.01f, 1f)] public float SourceScale = 0.25f;

		[Tooltip("Свои настройки вместо настроек бандла по умолчанию.")]
		public bool OverrideSettings;
		public TextureBakeSettings Settings = new();

		[Header("Generated")]
		[FormerlySerializedAs("AtlasRect")]
		[Tooltip("Прямоугольник в атласе (UV 0..1) — пишет упаковщик.")]
		public Rect Rect;
		[Tooltip("Размер в атласе, пиксели — пишет упаковщик.")]
		public Vector2Int PackedPixels;
		[Tooltip("Запечённая текстура (бандл «Отдельные текстуры») — её и ставь в материал.")]
		public Texture2D Output;
		[Tooltip("Запечённая маска (бандл «Отдельные текстуры»).")]
		public Texture2D OutputMask;

		public bool HasMask => Mask != null || Mask2 != null;
	}

	/// <summary>
	/// Привязка элемента тайлящегося атласа к слою материала (шейдер PixelRender Source, Atlas Layers): после упаковки
	/// упаковщик пишет в материал атлас (_Layer{N}) и прямоугольник элемента (_LayerRect{N}). Так материал с обычными
	/// UV (дорога, террейн) берёт текстуру из атласа без правки меша.
	/// </summary>
	[Serializable]
	public class TextureBundleBinding
	{
		public Material Material;
		[Range(0, 3)] public int Layer;
		[Tooltip("id элемента бандла.")]
		public string Id;
	}

	/// <summary>
	/// Бандл текстур: исходники в хорошем разрешении → PS1-настройки на каждую → упаковщик собирает атлас
	/// (Tools → Pixel Render → Texture Bundles или кнопка Pack в инспекторе; при изменении исходника — сам).
	/// На выходе — атлас цвета и, если у кого-то есть маска, атлас маски (R); прямоугольники — в элементах.
	/// </summary>
	[CreateAssetMenu(menuName = "Pixel Render/Texture Bundle", fileName = "TextureBundle", order = 200)]
	public class TextureBundle : ScriptableObject
	{
		[Header("Pack")]
		[Tooltip("Атлас — всё в одну текстуру, элементы по прямоугольникам (не тайлится). " +
		         "Отдельные текстуры — каждый элемент в свой файл <id>.png с повтором (тайлится, для материалов стен, земли, дороги). " +
		         "Атлас с повтором — все в одну текстуру, элементы выровнены по степени двойки; шейдер (PixelRender Source, " +
		         "Atlas Tiles) мостит поверхность внутри элемента, прямоугольник — в UV1 вершин.")]
		public TextureBundleKind Kind = TextureBundleKind.Atlas;
		[Tooltip("Плотность для элементов с размером в метрах: пикселей на метр.")]
		public float TexelsPerMeter = 32f;
		[Tooltip("Отступ между элементами атласа (пиксели, заливаются краем элемента).")]
		public int Padding = 2;
		public int MaxAtlasSize = 512;
		[Tooltip("Куда писать результат (папка в Assets). Пусто — папка Baked рядом с бандлом.")]
		public string OutputFolder = "";
		[Tooltip("Имя файлов атласа (без расширения). Пусто — имя бандла.")]
		public string OutputName = "";
		[Tooltip("Мипы держат тонкие линии (переплёты окон, швы): линия в 1 тексель остаётся на мипах, пока помещается. " +
		         "Маска атласа тогда строит мипы по себе, а не по выбору пикселей цвета.")]
		public bool MipLines;
		[Tooltip("Пересобирать автоматически при изменении исходников и настроек.")]
		public bool AutoPack = true;

		[Header("Defaults")]
		[Tooltip("Настройки для элементов без своих (Override Settings выключен).")]
		public TextureBakeSettings Defaults = new();

		[Header("Entries")]
		public List<TextureBundleEntry> Entries = new();

		[Tooltip("«Атлас с повтором»: какие материалы и слои берут элементы бандла (упаковщик обновляет их сам).")]
		public List<TextureBundleBinding> Bindings = new();

		[Header("Generated (пишет упаковщик)")]
		[FormerlySerializedAs("AtlasAlbedo")] public Texture2D Atlas;
		[FormerlySerializedAs("AtlasMask")] public Texture2D AtlasMask;

		public TextureBakeSettings SettingsOf(TextureBundleEntry entry) =>
			entry != null && entry.OverrideSettings && entry.Settings != null ? entry.Settings : Defaults;

		public string FileName => string.IsNullOrEmpty(OutputName) ? name : OutputName;

		/// <summary>Прямоугольник элемента в атласе (UV, x/y — угол, z/w — размер); нет — (0, 0, 0, 0).</summary>
		public Vector4 RectOf(string id)
		{
			var e = Find(id);
			return e != null && e.Rect.width > 0f ? new Vector4(e.Rect.x, e.Rect.y, e.Rect.width, e.Rect.height) : Vector4.zero;
		}

		public TextureBundleEntry Find(string id)
		{
			foreach (var e in Entries)
				if (e != null && e.Id == id)
					return e;
			return null;
		}
	}
}
