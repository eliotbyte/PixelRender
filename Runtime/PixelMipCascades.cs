using UnityEngine;

namespace EliotByte.PixelRender
{
	/// <summary>
	/// Каскады пиксельных мипов (как каскады теней): по расстоянию от камеры текстуры всех поверхностей
	/// переходят на более крупные мипы. Каскад задаёт детализацию — долю опорной плотности текселей в мире
	/// (Texel Density, текселей на метр): поверхность переходит на мип крупнее, только когда её плотность хотя бы вдвое выше целевой.
	/// Поэтому дом с плотной текстурой и террейн с редкой вдали выглядят одинаково крупно.
	/// Мипы текстур — запечённые «пиксельные» (Assets → Pixel Render → Pixel Mips), без размытия.
	/// Без этого компонента шейдеры PixelRender работают по-старому (пропуск текселей по размеру клетки).
	/// </summary>
	[ExecuteAlways]
	[RequireComponent(typeof(Camera))]
	[AddComponentMenu("Pixel Render/Pixel Mip Cascades")]
	public class PixelMipCascades : MonoBehaviour
	{
		public const int MaxCascades = 8;

		public enum SelectMode
		{
			[InspectorName("Screen (texels per cell)")] Screen = 0,
			[InspectorName("World Density (legacy)")] WorldDensity = 1,
		}

		public enum DebugView
		{
			None = 0,
			[InspectorName("Mip Levels")] MipLevels = 1,
			[InspectorName("Cascades")] Cascades = 2,
		}

		[Tooltip("Screen — мип по следу на экране: сколько текселей попадает в клетку (пиксель картинки). Не зависит от размера " +
		         "клетки, разрешения, угла обзора и плотности текстуры: дом, дерево и террейн на одном расстоянии дают тексели " +
		         "одного экранного размера, а в обычном рендере без пикселизации мипы сами становятся мельче. " +
		         "World Density — старый режим: целевая плотность в мире (текс/м) по каскадам; верна только для одного размера клетки.")]
		public SelectMode Mode = SelectMode.Screen;

		[Tooltip("Режим Screen: текселей на клетку в каскаде (1 — тексель ≈ клетка, 2 — вдвое мельче, 0.5 — вдвое крупнее). " +
		         "Мип берётся самый крупный, у которого текселей на клетку не меньше этого числа. По умолчанию подобрано под " +
		         "прежнюю настройку домов при клетке 4 px.")]
		public float[] CellTexels = { 1.3f, 1.3f, 1.23f, 0.98f, 0.69f, 0.54f, 0.46f, 0.34f };

		[Tooltip("Опорная плотность текселей в мире (текселей на метр) — это «100%» детализации каскада. " +
		         "Поверхность хотя бы вдвое плотнее целевой берёт мип покрупнее; остальные — исходную текстуру.")]
		[Min(0.5f)] public float TexelDensity = 32f;

		[Tooltip("Дальность последнего каскада, м. Дальше — детализация последнего каскада.")]
		[Min(1f)] public float MaxDistance = 150f;

		[Tooltip("Число каскадов.")]
		[Range(1, MaxCascades)] public int CascadeCount = 4;

		[Tooltip("Границы каскадов — доля Max Distance (по возрастанию, их на одну меньше, чем каскадов).")]
		public float[] Splits = { 0.1f, 0.25f, 0.5f, 0.65f, 0.75f, 0.85f, 0.95f };

		[Tooltip("Детализация каскада — доля опорной плотности (1 = 100%, 0.5 = 50% — в 2 раза крупнее и т. д.).")]
		public float[] Detail = { 1f, 0.5f, 0.25f, 0.125f, 0.0625f, 0.03125f, 0.015625f, 0.0078125f };

		[Tooltip("Не мельче экрана: в клетку попадает не больше одного текселя (иначе дальние поверхности рябят при движении). " +
		         "Выключи, чтобы мипы зависели только от каскадов.")]
		public bool ScreenLimit = true;

		[Tooltip("Сдвиг уровня мипа для всех поверхностей (+1 — всё вдвое крупнее).")]
		[Range(-2, 4)] public int LevelBias;

		[Tooltip("Отладка: подкрасить поверхности по уровню мипа (синий 0, зелёный 1, жёлтый 2, оранжевый 3, красный 4…) или по каскаду.")]
		public DebugView DebugMode = DebugView.None;

		private static readonly int ParamsId = Shader.PropertyToID("_PixelMipParams");
		private static readonly int Params2Id = Shader.PropertyToID("_PixelMipParams2");
		private static readonly int CascadeEndId = Shader.PropertyToID("_PixelMipCascadeEnd");
		private static readonly int CascadeDetailId = Shader.PropertyToID("_PixelMipCascadeDetail");

		private readonly float[] _ends = new float[MaxCascades];
		private readonly float[] _details = new float[MaxCascades];

		/// <summary>Доля Max Distance, где кончается каскад index (последний — 1).</summary>
		public float SplitAt(int index)
		{
			int count = Mathf.Clamp(CascadeCount, 1, MaxCascades);
			if (index >= count - 1) return 1f;
			float previous = index > 0 ? SplitAt(index - 1) : 0f;
			float value = Splits != null && index < Splits.Length ? Splits[index] : (index + 1f) / count;
			return Mathf.Clamp(value, previous, 1f);
		}

		/// <summary>Режим Screen: текселей на клетку в каскаде.</summary>
		public float CellTexelsAt(int index)
		{
			if (CellTexels != null && CellTexels.Length > 0)
				return Mathf.Max(CellTexels[Mathf.Clamp(index, 0, CellTexels.Length - 1)], 1e-3f);
			return 1f;
		}

		private Camera _camera;
		private PixelRenderManager _manager;

		/// <summary>
		/// Размер клетки в мире на расстоянии 1 м (м): клетка = пиксель картинки. В пиксельном рендере — Cell Pixels пикселей
		/// экрана; в обычном рендере в уменьшенном разрешении камера рендерит в текстуру, где пиксель и есть клетка; без
		/// пиксельного рендера — пиксель экрана.
		/// </summary>
		public float CellFootprint()
		{
			if (_camera == null) _camera = GetComponent<Camera>();
			if (_manager == null) _manager = GetComponent<PixelRenderManager>();
			if (_camera == null) return 0f;

			int height = Mathf.Max(1, _camera.pixelHeight);
			float cell = _manager != null && _manager.isActiveAndEnabled && !_manager.PlainActive ? _manager.CellSize(height) : 1f;
			return cell * 2f * Mathf.Tan(_camera.fieldOfView * 0.5f * Mathf.Deg2Rad) / height;
		}

		/// <summary>Детализация каскада (доля опорной плотности).</summary>
		public float DetailAt(int index)
		{
			if (Detail != null && Detail.Length > 0)
				return Mathf.Max(Detail[Mathf.Clamp(index, 0, Detail.Length - 1)], 1e-4f);
			return Mathf.Pow(0.5f, index);
		}

		private void OnEnable() => Apply();
		private void Update() => Apply();
		private void OnValidate()
		{
			EnsureArrays();
			Apply();
		}

		private void OnDisable()
		{
			// Без компонента — старый пропуск текселей.
			Shader.SetGlobalVector(ParamsId, Vector4.zero);
			Shader.SetGlobalVector(Params2Id, Vector4.zero);
		}

		public void EnsureArrays()
		{
			if (Splits == null || Splits.Length != MaxCascades - 1)
			{
				var splits = new float[MaxCascades - 1];
				for (int i = 0; i < splits.Length; i++)
					splits[i] = Splits != null && i < Splits.Length ? Splits[i] : (i + 1f) / MaxCascades;
				Splits = splits;
			}

			if (CellTexels == null || CellTexels.Length != MaxCascades)
			{
				var cellTexels = new float[MaxCascades];
				for (int i = 0; i < cellTexels.Length; i++)
					cellTexels[i] = CellTexels != null && i < CellTexels.Length ? CellTexels[i] : 1f;
				CellTexels = cellTexels;
			}

			if (Detail == null || Detail.Length != MaxCascades)
			{
				var detail = new float[MaxCascades];
				for (int i = 0; i < detail.Length; i++)
					detail[i] = Detail != null && i < Detail.Length ? Detail[i] : Mathf.Pow(0.5f, i);
				Detail = detail;
			}
		}

		public void Apply()
		{
			int count = Mathf.Clamp(CascadeCount, 1, MaxCascades);

			for (int i = 0; i < MaxCascades; i++)
			{
				int c = Mathf.Min(i, count - 1);
				_ends[i] = i >= count - 1 ? float.MaxValue : SplitAt(c) * MaxDistance;
				_details[i] = Mode == SelectMode.Screen ? CellTexelsAt(c) : DetailAt(c);
			}

			Shader.SetGlobalFloatArray(CascadeEndId, _ends);
			Shader.SetGlobalFloatArray(CascadeDetailId, _details);
			Shader.SetGlobalVector(ParamsId, new Vector4(isActiveAndEnabled ? 1f : 0f, TexelDensity, ScreenLimit ? 1f : 0f, count));
			Shader.SetGlobalVector(Params2Id, new Vector4(LevelBias, (float)DebugMode, Mode == SelectMode.Screen ? 1f : 0f, CellFootprint()));
		}

		private void OnDrawGizmosSelected()
		{
			// Границы каскадов — окружности вокруг камеры на её высоте (цвета — как в отладке «Cascades»).
			int count = Mathf.Clamp(CascadeCount, 1, MaxCascades);
			Vector3 center = transform.position;

			for (int i = 0; i < count; i++)
			{
				Gizmos.color = CascadeColor(i);
				float radius = SplitAt(i) * MaxDistance;
				const int segments = 96;
				Vector3 previous = center + new Vector3(radius, 0f, 0f);

				for (int s = 1; s <= segments; s++)
				{
					float angle = s * Mathf.PI * 2f / segments;
					Vector3 point = center + new Vector3(Mathf.Cos(angle) * radius, 0f, Mathf.Sin(angle) * radius);
					Gizmos.DrawLine(previous, point);
					previous = point;
				}
			}
		}

		/// <summary>Цвет каскада/уровня (как в отладочной подкраске шейдера).</summary>
		public static Color CascadeColor(int index)
		{
			switch (Mathf.Clamp(index, 0, 7))
			{
				case 0: return new Color(0.2f, 0.45f, 1f);
				case 1: return new Color(0.1f, 0.85f, 0.3f);
				case 2: return new Color(1f, 0.9f, 0.1f);
				case 3: return new Color(1f, 0.5f, 0.1f);
				case 4: return new Color(1f, 0.15f, 0.15f);
				case 5: return new Color(0.85f, 0.2f, 0.9f);
				case 6: return new Color(0.5f, 0.5f, 0.5f);
				default: return Color.white;
			}
		}
	}
}
