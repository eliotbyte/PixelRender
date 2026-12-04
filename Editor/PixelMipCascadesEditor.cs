using UnityEditor;
using UnityEngine;

namespace EliotByte.PixelRender.Editor
{
	/// <summary>Инспектор каскадов пиксельных мипов: полоса с перетаскиваемыми границами (как у каскадов теней URP).</summary>
	[CustomEditor(typeof(PixelMipCascades))]
	public class PixelMipCascadesEditor : UnityEditor.Editor
	{
		private const float BarHeight = 34f;
		private const float HandleWidth = 8f;
		private const float MinGap = 0.01f;

		private SerializedProperty _mode, _cellTexels, _density, _maxDistance, _count, _splits, _detail, _screenLimit, _bias, _debug;
		private int _dragging = -1;

		private void OnEnable()
		{
			((PixelMipCascades)target).EnsureArrays();
			_mode = serializedObject.FindProperty(nameof(PixelMipCascades.Mode));
			_cellTexels = serializedObject.FindProperty(nameof(PixelMipCascades.CellTexels));
			_density = serializedObject.FindProperty(nameof(PixelMipCascades.TexelDensity));
			_maxDistance = serializedObject.FindProperty(nameof(PixelMipCascades.MaxDistance));
			_count = serializedObject.FindProperty(nameof(PixelMipCascades.CascadeCount));
			_splits = serializedObject.FindProperty(nameof(PixelMipCascades.Splits));
			_detail = serializedObject.FindProperty(nameof(PixelMipCascades.Detail));
			_screenLimit = serializedObject.FindProperty(nameof(PixelMipCascades.ScreenLimit));
			_bias = serializedObject.FindProperty(nameof(PixelMipCascades.LevelBias));
			_debug = serializedObject.FindProperty(nameof(PixelMipCascades.DebugMode));
		}

		public override void OnInspectorGUI()
		{
			serializedObject.Update();

			EditorGUILayout.PropertyField(_mode, new GUIContent("Mode", _mode.tooltip));
			bool screen = _mode.enumValueIndex == (int)PixelMipCascades.SelectMode.Screen;
			if (!screen)
				EditorGUILayout.PropertyField(_density, new GUIContent("Texel Density (текс/м)", _density.tooltip));
			EditorGUILayout.PropertyField(_maxDistance, new GUIContent("Max Distance (м)", _maxDistance.tooltip));
			EditorGUILayout.PropertyField(_count, new GUIContent("Cascade Count", _count.tooltip));

			int count = Mathf.Clamp(_count.intValue, 1, PixelMipCascades.MaxCascades);
			float maxDistance = Mathf.Max(_maxDistance.floatValue, 1f);

			EditorGUILayout.Space(4f);
			DrawBar(count, maxDistance);
			EditorGUILayout.Space(4f);

			for (int i = 0; i < count; i++)
			{
				float from = i > 0 ? Split(i - 1, count) * maxDistance : 0f;
				float to = Split(i, count) * maxDistance;
				SerializedProperty detail = _detail.GetArrayElementAtIndex(i);

				using (new EditorGUILayout.HorizontalScope())
				{
					Rect swatch = GUILayoutUtility.GetRect(12f, 18f, GUILayout.Width(12f));
					EditorGUI.DrawRect(new Rect(swatch.x, swatch.y + 3f, 10f, 12f), PixelMipCascades.CascadeColor(i));
					string range = i == count - 1 ? $"{from:0.#} м и дальше" : $"{from:0.#}–{to:0.#} м";
					EditorGUILayout.LabelField($"Каскад {i}", range, GUILayout.MinWidth(200f));
				}

				EditorGUI.indentLevel++;
				if (screen)
				{
					SerializedProperty texels = _cellTexels.GetArrayElementAtIndex(i);
					texels.floatValue = EditorGUILayout.Slider(new GUIContent("Текселей на клетку",
							"1 — тексель ≈ клетка (пиксель картинки), 2 — вдвое мельче, 0.5 — вдвое крупнее. Одинаково для любой " +
							"текстуры, размера клетки и разрешения."),
						texels.floatValue, 0.1f, 4f);
					EditorGUI.indentLevel--;
					continue;
				}
				float percent = EditorGUILayout.Slider(new GUIContent("Детализация, %",
						"Доля опорной плотности. 100% — Texel Density, 50% — вдвое реже (на мип крупнее у текстуры с опорной плотностью)."),
					detail.floatValue * 100f, 1f, 400f);
				detail.floatValue = Mathf.Max(percent / 100f, 0.0001f);
				float targetDensity = _density.floatValue * detail.floatValue;
				EditorGUILayout.LabelField(" ", $"≈ {targetDensity:0.##} текс/м ({1f / Mathf.Max(targetDensity, 1e-4f) * 100f:0.#} см на тексель)",
					EditorStyles.miniLabel);
				EditorGUI.indentLevel--;
			}

			EditorGUILayout.Space(6f);
			EditorGUILayout.PropertyField(_screenLimit, new GUIContent("Не мельче экрана", _screenLimit.tooltip));
			EditorGUILayout.PropertyField(_bias, new GUIContent("Сдвиг уровня", _bias.tooltip));
			EditorGUILayout.PropertyField(_debug, new GUIContent("Отладка", _debug.tooltip));

			EditorGUILayout.HelpBox("Мипы текстур запекаются по своему алгоритму: Assets → Pixel Render → Pixel Mips (на текстуре или папке). " +
			                        "Текстуры без запечённых мипов тоже работают — тогда уровень = пропуск текселей с шагом 2^уровень.",
				MessageType.None);

			if (serializedObject.ApplyModifiedProperties())
				((PixelMipCascades)target).Apply();
		}

		private float Split(int index, int count)
		{
			if (index >= count - 1) return 1f;
			float previous = index > 0 ? Split(index - 1, count) : 0f;
			return Mathf.Clamp(_splits.GetArrayElementAtIndex(index).floatValue, previous, 1f);
		}

		private void DrawBar(int count, float maxDistance)
		{
			Rect bar = GUILayoutUtility.GetRect(0f, BarHeight, GUILayout.ExpandWidth(true));
			bar = EditorGUI.IndentedRect(bar);
			Event e = Event.current;
			var label = new GUIStyle(EditorStyles.miniBoldLabel) { alignment = TextAnchor.MiddleCenter, wordWrap = false };
			label.normal.textColor = Color.black;

			float start = 0f;
			for (int i = 0; i < count; i++)
			{
				float end = Split(i, count);
				var segment = new Rect(bar.x + start * bar.width, bar.y, (end - start) * bar.width, bar.height);
				Color color = PixelMipCascades.CascadeColor(i);
				EditorGUI.DrawRect(segment, Color.Lerp(color, Color.white, 0.25f));

				bool screenMode = _mode.enumValueIndex == (int)PixelMipCascades.SelectMode.Screen;
				float percent = _detail.GetArrayElementAtIndex(i).floatValue * 100f;
				string value = screenMode ? $"{_cellTexels.GetArrayElementAtIndex(i).floatValue:0.##}т" : $"{percent:0.#}%";
				string text = segment.width > 70f
					? $"{i}  ·  {value}\n{(end - start) * 100f:0.#}% · до {(i == count - 1 ? "∞" : $"{end * maxDistance:0.#} м")}"
					: segment.width > 26f ? (screenMode ? $"{_cellTexels.GetArrayElementAtIndex(i).floatValue:0.#}" : $"{percent:0}%") : "";
				GUI.Label(segment, text, label);
				start = end;
			}

			// Границы: перетаскиваются мышью.
			for (int i = 0; i < count - 1; i++)
			{
				float x = bar.x + Split(i, count) * bar.width;
				var handle = new Rect(x - HandleWidth * 0.5f, bar.y, HandleWidth, bar.height);
				EditorGUI.DrawRect(new Rect(x - 1f, bar.y, 2f, bar.height), new Color(0.1f, 0.1f, 0.1f));
				EditorGUIUtility.AddCursorRect(handle, MouseCursor.ResizeHorizontal);

				if (e.type == EventType.MouseDown && e.button == 0 && handle.Contains(e.mousePosition))
				{
					_dragging = i;
					GUIUtility.hotControl = GUIUtility.GetControlID(FocusType.Passive);
					e.Use();
				}
			}

			if (_dragging >= 0 && e.type == EventType.MouseDrag)
			{
				float min = _dragging > 0 ? Split(_dragging - 1, count) + MinGap : MinGap;
				float max = _dragging < count - 2 ? Split(_dragging + 1, count) - MinGap : 1f - MinGap;
				float value = Mathf.Clamp((e.mousePosition.x - bar.x) / bar.width, min, max);
				_splits.GetArrayElementAtIndex(_dragging).floatValue = value;
				GUI.changed = true;
				e.Use();
			}

			if (_dragging >= 0 && (e.type == EventType.MouseUp || e.rawType == EventType.MouseUp))
			{
				_dragging = -1;
				GUIUtility.hotControl = 0;
				e.Use();
			}

			EditorGUILayout.LabelField(" ", "Тяни границы на полосе. В сегменте: детализация · доля дальности · граница.",
				EditorStyles.centeredGreyMiniLabel);
		}
	}
}
