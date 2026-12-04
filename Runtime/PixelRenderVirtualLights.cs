using System.Collections.Generic;
using UnityEngine;

namespace EliotByte.PixelRender
{
	/// <summary>Где считается освещение шейдеров PixelRender.</summary>
	public enum PixelLightingMode
	{
		/// <summary>В центре каждой клетки (как раньше).</summary>
		PerPixel = 0,
		/// <summary>В вершинах, с интерполяцией по треугольнику (Гуро, как на PS1). Тень солнца остаётся по клетке.</summary>
		Vertex = 1,
	}

	/// <summary>
	/// Виртуальная лампа: данные для шейдера, не Unity Light. Без теней. Затухание (1 − d/Range)², освещённость —
	/// Color × затухание × косинус «мягкой сферы» × лепесток излучения.
	/// </summary>
	public struct PixelVirtualLight
	{
		public Vector3 Position;
		/// <summary>Радиус действия, м.</summary>
		public float Range;
		/// <summary>Цвет × сила, линейный.</summary>
		public Color Color;
		/// <summary>Мягкий радиус, м: вблизи свет растекается на ~этот радиус. 0 — общий (<see cref="PixelRenderVirtualLights.SoftRadius"/>).</summary>
		public float SoftRadius;
		/// <summary>Ось лепестка излучения (нормализованная).</summary>
		public Vector3 Axis;
		/// <summary>Степень лепестка: 0 — во все стороны, 1 — Ламберт (поверхность, окно), больше — уже (прожектор).</summary>
		public float Lobe;
		/// <summary>
		/// Затухание по обратному квадрату: Color / (d² + SoftRadius²), к Range плавно гаснет — как настоящий источник
		/// (прямой свет ламп, окон). Выключено — мягкое (1 − d/Range)² (вторичные отскоки).
		/// </summary>
		public bool InverseSquare;
	}

	/// <summary>
	/// Глобальный буфер виртуальных ламп и режим освещения для шейдеров PixelRender (PixelRenderLighting.hlsl).
	/// Кто-то (например, система имитации глобального освещения игры) раз в кадр вызывает <see cref="Upload"/>.
	/// Буфер держится всегда (пустой, если ламп нет), чтобы шейдеру всегда было что читать.
	/// </summary>
	public static class PixelRenderVirtualLights
	{
		public const int MaxLights = 256;

		private static readonly int BufferId = Shader.PropertyToID("_PixelRenderVirtualLights");
		private static readonly int ParamsId = Shader.PropertyToID("_PixelRenderLightingParams");
		private static readonly int DebugId = Shader.PropertyToID("_PixelRenderLightingDebug");
		private static readonly Vector4[] Data = new Vector4[MaxLights * 3];
		private static GraphicsBuffer _buffer;
		private static int _count;

		/// <summary>Режим освещения (глобально для всех материалов PixelRender).</summary>
		public static PixelLightingMode Mode { get; private set; } = PixelLightingMode.PerPixel;
		/// <summary>Мягкий радиус ламп по умолчанию, м.</summary>
		public static float SoftRadius { get; private set; } = 0.5f;
		/// <summary>Общий множитель ламп.</summary>
		public static float Intensity { get; private set; } = 1f;
		/// <summary>Отладка: показывать только свет виртуальных ламп (без солнца и окружения).</summary>
		public static bool DebugVirtualOnly { get; private set; }
		/// <summary>Отладка (для тестов): канал 0 — всё, 1 — лампы, 2 — солнце, 3 — окружение, 4 — источники URP.</summary>
		public static int DebugChannel = 0;
		/// <summary>Сколько ламп сейчас в буфере.</summary>
		public static int Count => _count;

#if UNITY_EDITOR
		[UnityEditor.InitializeOnLoadMethod]
		private static void EditorInit()
		{
			UnityEditor.AssemblyReloadEvents.beforeAssemblyReload -= Release;
			UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += Release;
			UnityEditor.EditorApplication.delayCall += Apply;
		}
#endif

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
		private static void RuntimeInit()
		{
			Application.quitting -= Release;
			Application.quitting += Release;
			Apply();
		}



		/// <summary>Режим и общие параметры.</summary>
		public static void Configure(PixelLightingMode mode, float softRadius, float intensity, bool debugVirtualOnly = false)
		{
			Mode = mode;
			DebugVirtualOnly = debugVirtualOnly;
			SoftRadius = Mathf.Max(0.001f, softRadius);
			Intensity = Mathf.Max(0f, intensity);
			Apply();
		}

		/// <summary>Залить лампы (первые <paramref name="count"/> из списка, не больше <see cref="MaxLights"/>).</summary>
		public static void Upload(IReadOnlyList<PixelVirtualLight> lights, int count)
		{
			count = Mathf.Clamp(count, 0, Mathf.Min(MaxLights, lights?.Count ?? 0));

			for (int i = 0; i < count; i++)
			{
				var light = lights[i];
				Vector3 axis = light.Axis.sqrMagnitude > 1e-8f ? light.Axis.normalized : Vector3.up;
				Data[i * 3] = new Vector4(light.Position.x, light.Position.y, light.Position.z, Mathf.Max(0.01f, light.Range));
				float soft = light.InverseSquare ? -Mathf.Max(0.05f, light.SoftRadius) : Mathf.Max(0f, light.SoftRadius);
				Data[i * 3 + 1] = new Vector4(light.Color.r, light.Color.g, light.Color.b, soft);
				Data[i * 3 + 2] = new Vector4(axis.x, axis.y, axis.z, Mathf.Max(0f, light.Lobe));
			}

			_count = count;
			EnsureBuffer();

			if (count > 0)
				_buffer.SetData(Data, 0, 0, count * 3);

			Apply();
		}

		/// <summary>Убрать все лампы и вернуть попиксельный режим.</summary>
		public static void Clear()
		{
			_count = 0;
			Mode = PixelLightingMode.PerPixel;
			DebugVirtualOnly = false;
			Apply();
		}

		private static void EnsureBuffer()
		{
			if (_buffer != null && _buffer.IsValid())
				return;

			_buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, MaxLights * 3, 16);
			_buffer.SetData(Data);
		}

		private static void Apply()
		{
			EnsureBuffer();
			Shader.SetGlobalBuffer(BufferId, _buffer);
			Shader.SetGlobalVector(ParamsId, new Vector4((float)Mode, SoftRadius, Intensity, _count));
			Shader.SetGlobalFloat(DebugId, DebugChannel > 0 ? DebugChannel : DebugVirtualOnly ? 1f : 0f);
		}

		private static void Release()
		{
			_buffer?.Release();
			_buffer = null;
		}
	}
}
