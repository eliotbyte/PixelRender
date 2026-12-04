using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace EliotByte.PixelRender.Editor
{
	/// <summary>
	/// Инспектор бандла: перетащи текстуры → элементы; у каждого — размер, PS1-настройки и превью «исходник → результат»
	/// с палитрой. Изменения пересобирают атлас сами (Auto Pack) или по кнопке Pack.
	/// </summary>
	[CustomEditor(typeof(TextureBundle), true)]
	public class TextureBundleEditor : UnityEditor.Editor
	{
		private const string MaskSuffixGlass = "_glass", MaskSuffixMask = "_mask", MaskSuffixLight = "_light";

		private class Preview
		{
			public string Key;
			public BakedTexture Baked;
			public Texture2D Texture;
		}

		private readonly Dictionary<int, Preview> _previews = new();
		private readonly HashSet<int> _expanded = new();
		private bool _showDefaults = true, _showAtlas = true;
		private static float _zoom = 4f;

		private TextureBundle Bundle => (TextureBundle)target;

		private void OnDisable()
		{
			foreach (var p in _previews.Values)
				if (p.Texture != null) DestroyImmediate(p.Texture);
			_previews.Clear();
		}

		public override void OnInspectorGUI()
		{
			serializedObject.Update();

			DrawToolbar();
			EditorGUILayout.Space(4f);

			EditorGUILayout.LabelField("Упаковка", EditorStyles.boldLabel);
			Prop(nameof(TextureBundle.Kind), "Вид");
			int kind = serializedObject.FindProperty(nameof(TextureBundle.Kind)).enumValueIndex;
			bool atlas = kind != (int)TextureBundleKind.Separate;
			Prop(nameof(TextureBundle.TexelsPerMeter), "Плотность, пикс/м");
			if (kind == (int)TextureBundleKind.Atlas)
				Prop(nameof(TextureBundle.Padding), "Отступ, пикс");
			if (atlas)
			{
				Prop(nameof(TextureBundle.MaxAtlasSize), "Макс. размер атласа");
			}
			Prop(nameof(TextureBundle.MipLines), "Мипы держат линии");
			Prop(nameof(TextureBundle.OutputFolder), "Папка результата");
			EditorGUILayout.LabelField(" ", "→ " + TextureBundlePacker.OutputFolderOf(Bundle), EditorStyles.miniLabel);
			if (atlas)
				Prop(nameof(TextureBundle.OutputName), "Имя файла");

			EditorGUILayout.Space(4f);
			_showDefaults = EditorGUILayout.Foldout(_showDefaults, "Настройки по умолчанию (PS1)", true, EditorStyles.foldoutHeader);
			if (_showDefaults)
			{
				EditorGUI.indentLevel++;
				DrawSettings(serializedObject.FindProperty(nameof(TextureBundle.Defaults)));
				EditorGUI.indentLevel--;
			}

			EditorGUILayout.Space(6f);
			if (Bundle.Kind != TextureBundleKind.Separate)
			{
				_showAtlas = EditorGUILayout.Foldout(_showAtlas, "Атлас (результат)", true, EditorStyles.foldoutHeader);
				if (_showAtlas)
					DrawAtlas();
			}
			EditorGUILayout.Space(6f);
			EditorGUILayout.LabelField($"Элементы ({Bundle.Entries.Count})", EditorStyles.boldLabel);
			DrawDropArea();
			_zoom = EditorGUILayout.Slider("Зум превью", _zoom, 1f, 12f);

			var entries = serializedObject.FindProperty(nameof(TextureBundle.Entries));
			int remove = -1;
			for (int i = 0; i < entries.arraySize; i++)
				if (DrawEntry(entries.GetArrayElementAtIndex(i), i))
					remove = i;
			if (remove >= 0)
			{
				entries.DeleteArrayElementAtIndex(remove);
				_previews.Clear();
			}

			if (GUILayout.Button("+ Пустой элемент"))
			{
				entries.arraySize++;
				var e = entries.GetArrayElementAtIndex(entries.arraySize - 1);
				e.FindPropertyRelative(nameof(TextureBundleEntry.Id)).stringValue = "new_item";
				e.FindPropertyRelative(nameof(TextureBundleEntry.Source)).objectReferenceValue = null;
				e.FindPropertyRelative(nameof(TextureBundleEntry.Mask)).objectReferenceValue = null;
				e.FindPropertyRelative(nameof(TextureBundleEntry.Mask2)).objectReferenceValue = null;
				_expanded.Add(entries.arraySize - 1);
			}

			if (Bundle.Kind == TextureBundleKind.TiledAtlas)
			{
				EditorGUILayout.Space(6f);
				var bindings = serializedObject.FindProperty(nameof(TextureBundle.Bindings));
				EditorGUILayout.PropertyField(bindings, new GUIContent($"Привязки к материалам ({bindings.arraySize})", bindings.tooltip), true);
			}


			bool changed = serializedObject.ApplyModifiedProperties();
			if (changed && Bundle.AutoPack)
				TextureBundlePacker.Schedule(Bundle);
		}

		private void Prop(string name, string label)
		{
			var p = serializedObject.FindProperty(name);
			EditorGUILayout.PropertyField(p, new GUIContent(label, p.tooltip));
		}

		private void DrawToolbar()
		{
			using (new EditorGUILayout.HorizontalScope())
			{
				if (GUILayout.Button(TextureBundlePacker.IsPacking ? "Упаковка…" : "Pack", GUILayout.Height(24f), GUILayout.Width(90f)))
				{
					serializedObject.ApplyModifiedProperties();
					TextureBundlePacker.Pack(Bundle);
					GUIUtility.ExitGUI();
				}
				var auto = serializedObject.FindProperty(nameof(TextureBundle.AutoPack));
				auto.boolValue = GUILayout.Toggle(auto.boolValue, new GUIContent(" Auto Pack", auto.tooltip), GUILayout.Height(24f));
				GUILayout.FlexibleSpace();
				if (Bundle.Kind == TextureBundleKind.Separate)
					GUILayout.Label($"{Bundle.Entries.Count} текстур", EditorStyles.miniLabel);
				else if (Bundle.Atlas != null)
					GUILayout.Label($"{Bundle.Atlas.width}×{Bundle.Atlas.height}{(Bundle.AtlasMask != null ? " + маска" : "")}", EditorStyles.miniLabel);
			}
		}

		private static void DrawSettings(SerializedProperty s)
		{
			var resample = s.FindPropertyRelative(nameof(TextureBakeSettings.Resample));
			EditorGUILayout.PropertyField(resample, new GUIContent("Уменьшение", resample.tooltip));
			if (resample.enumValueIndex == (int)TextureResample.Smart)
				EditorGUILayout.PropertyField(s.FindPropertyRelative(nameof(TextureBakeSettings.Detail)), new GUIContent("Держать линии"));

			var depth = s.FindPropertyRelative(nameof(TextureBakeSettings.ColorDepth));
			EditorGUILayout.PropertyField(depth, new GUIContent("Цвет", depth.tooltip));
			if (depth.enumValueIndex == (int)TextureColorDepth.PaletteCustom)
				EditorGUILayout.PropertyField(s.FindPropertyRelative(nameof(TextureBakeSettings.PaletteSize)), new GUIContent("Цветов в палитре"));
			if (depth.enumValueIndex != (int)TextureColorDepth.Full24)
				EditorGUILayout.PropertyField(s.FindPropertyRelative(nameof(TextureBakeSettings.Dither)), new GUIContent("Дизеринг"));

			EditorGUILayout.PropertyField(s.FindPropertyRelative(nameof(TextureBakeSettings.AlphaCutoff)), new GUIContent("Порог альфы"));
			EditorGUILayout.PropertyField(s.FindPropertyRelative(nameof(TextureBakeSettings.Brightness)), new GUIContent("Яркость"));
			EditorGUILayout.PropertyField(s.FindPropertyRelative(nameof(TextureBakeSettings.Contrast)), new GUIContent("Контраст"));
			EditorGUILayout.PropertyField(s.FindPropertyRelative(nameof(TextureBakeSettings.Saturation)), new GUIContent("Насыщенность"));
		}

		// ---------- Элемент ----------

		/// <returns>true — элемент удалить.</returns>
		private bool DrawEntry(SerializedProperty e, int index)
		{
			TextureBundleEntry entry = index < Bundle.Entries.Count ? Bundle.Entries[index] : null;
			Preview preview = entry != null ? GetPreview(entry, index) : null;
			bool remove = false;

			using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
			{
				using (new EditorGUILayout.HorizontalScope())
				{
					bool open = _expanded.Contains(index);
					Rect foldRect = GUILayoutUtility.GetRect(14f, 28f, GUILayout.Width(14f), GUILayout.Height(28f));
					bool now = EditorGUI.Foldout(foldRect, open, GUIContent.none, true);
					if (now != open) { if (now) _expanded.Add(index); else _expanded.Remove(index); }

					Rect thumb = GUILayoutUtility.GetRect(28f, 28f, GUILayout.Width(28f), GUILayout.Height(28f));
					if (preview?.Texture != null)
						EditorGUI.DrawTextureTransparent(Fit(thumb, preview.Texture.width, preview.Texture.height), preview.Texture);

					string id = e.FindPropertyRelative(nameof(TextureBundleEntry.Id)).stringValue;
					string info = preview?.Baked != null
						? $"{preview.Baked.Width}×{preview.Baked.Height} · {preview.Baked.UniqueColors} цв.{(preview.Baked.Mask != null ? " · маска" : "")}{(entry.OverrideSettings ? " · свои настройки" : "")}"
						: entry?.Source == null ? "нет исходника" : "…";
					using (new EditorGUILayout.VerticalScope())
					{
						GUILayout.Label(string.IsNullOrEmpty(id) ? "(без id)" : id, EditorStyles.boldLabel);
						GUILayout.Label(info, EditorStyles.miniLabel);
					}
					GUILayout.FlexibleSpace();
					if (GUILayout.Button("✕", GUILayout.Width(22f)))
						remove = true;
				}

				if (!_expanded.Contains(index) || remove)
					return remove;

				EditorGUILayout.PropertyField(e.FindPropertyRelative(nameof(TextureBundleEntry.Id)));
				EditorGUILayout.PropertyField(e.FindPropertyRelative(nameof(TextureBundleEntry.Source)), new GUIContent("Исходник"));
				EditorGUILayout.PropertyField(e.FindPropertyRelative(nameof(TextureBundleEntry.Mask)), new GUIContent("Маска R (необяз.)"));
				EditorGUILayout.PropertyField(e.FindPropertyRelative(nameof(TextureBundleEntry.Mask2)), new GUIContent("Маска G (необяз.)"));

				var mode = e.FindPropertyRelative(nameof(TextureBundleEntry.SizeMode));
				EditorGUILayout.PropertyField(mode, new GUIContent("Размер"));
				EditorGUI.indentLevel++;
				switch ((TextureSizeMode)mode.enumValueIndex)
				{
					case TextureSizeMode.Pixels:
						EditorGUILayout.PropertyField(e.FindPropertyRelative(nameof(TextureBundleEntry.SizePixels)), new GUIContent("Пиксели"));
						break;
					case TextureSizeMode.SourceScale:
						EditorGUILayout.PropertyField(e.FindPropertyRelative(nameof(TextureBundleEntry.SourceScale)), new GUIContent("Масштаб"));
						break;
					default:
						EditorGUILayout.PropertyField(e.FindPropertyRelative(nameof(TextureBundleEntry.SizeMeters)), new GUIContent("Метры"));
						break;
				}
				EditorGUI.indentLevel--;

				var over = e.FindPropertyRelative(nameof(TextureBundleEntry.OverrideSettings));
				EditorGUILayout.PropertyField(over, new GUIContent("Свои настройки", over.tooltip));
				if (over.boolValue)
				{
					EditorGUI.indentLevel++;
					DrawSettings(e.FindPropertyRelative(nameof(TextureBundleEntry.Settings)));
					EditorGUI.indentLevel--;
				}

				if (Bundle.Kind == TextureBundleKind.Separate)
					using (new EditorGUI.DisabledScope(true))
					{
						EditorGUILayout.PropertyField(e.FindPropertyRelative(nameof(TextureBundleEntry.Output)), new GUIContent("Результат (в материал)"));
						if (entry?.OutputMask != null)
							EditorGUILayout.PropertyField(e.FindPropertyRelative(nameof(TextureBundleEntry.OutputMask)), new GUIContent("Маска (результат)"));
					}

				if (preview?.Baked != null)
					DrawPreview(entry, preview);
			}

			return remove;
		}

		private static void DrawPreview(TextureBundleEntry entry, Preview preview)
		{
			BakedTexture b = preview.Baked;
			EditorGUILayout.Space(4f);
			GUILayout.Label($"Исходник {b.SourceWidth}×{b.SourceHeight}  →  {b.Width}×{b.Height}, {b.UniqueColors} цветов" +
			                (b.Palette != null ? $", палитра {b.Palette.Length}" : ""), EditorStyles.miniBoldLabel);

			float h = Mathf.Min(b.Height * _zoom, 320f);
			float w = h * b.Width / Mathf.Max(1, b.Height);
			using (new EditorGUILayout.HorizontalScope())
			{
				Rect left = GUILayoutUtility.GetRect(w, h, GUILayout.Width(w), GUILayout.Height(h));
				if (entry.Source != null)
					EditorGUI.DrawTextureTransparent(left, entry.Source, ScaleMode.ScaleToFit);
				GUILayout.Space(6f);
				Rect right = GUILayoutUtility.GetRect(w, h, GUILayout.Width(w), GUILayout.Height(h));
				EditorGUI.DrawTextureTransparent(right, preview.Texture, ScaleMode.ScaleToFit);
				GUILayout.FlexibleSpace();
			}

			if (b.Palette != null)
			{
				const float cell = 12f;
				int perRow = Mathf.Max(1, Mathf.FloorToInt((EditorGUIUtility.currentViewWidth - 40f) / cell));
				int rows = (b.Palette.Length + perRow - 1) / perRow;
				Rect area = GUILayoutUtility.GetRect(perRow * cell, rows * cell);
				for (int i = 0; i < b.Palette.Length; i++)
					EditorGUI.DrawRect(new Rect(area.x + i % perRow * cell, area.y + i / perRow * cell, cell - 1f, cell - 1f), b.Palette[i]);
			}
		}

		private Preview GetPreview(TextureBundleEntry entry, int index)
		{
			if (entry.Source == null)
				return null;
			string key = PreviewKey(entry);
			if (_previews.TryGetValue(index, out var p) && p.Key == key)
				return p;

			if (p?.Texture != null) DestroyImmediate(p.Texture);
			var baked = TextureBaker.Bake(Bundle, entry);
			p = new Preview { Key = key, Baked = baked };
			if (baked != null)
			{
				p.Texture = new Texture2D(baked.Width, baked.Height, TextureFormat.RGBA32, false, false)
				{
					filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave,
				};
				p.Texture.SetPixels(baked.Pixels);
				p.Texture.Apply();
			}
			_previews[index] = p;
			return p;
		}

		private string PreviewKey(TextureBundleEntry entry)
		{
			string Stamp(Object o)
			{
				string path = o != null ? AssetDatabase.GetAssetPath(o) : null;
				return string.IsNullOrEmpty(path) || !File.Exists(path) ? "-" : path + File.GetLastWriteTimeUtc(path).Ticks;
			}
			return JsonUtility.ToJson(entry) + JsonUtility.ToJson(Bundle.SettingsOf(entry)) + Bundle.TexelsPerMeter + Stamp(entry.Source) + Stamp(entry.Mask) + Stamp(entry.Mask2);
		}

		// ---------- Добавление ----------

		private void DrawDropArea()
		{
			Rect area = GUILayoutUtility.GetRect(0f, 34f, GUILayout.ExpandWidth(true));
			GUI.Box(area, "Перетащи сюда текстуры (или выдели в Project и нажми справа)", EditorStyles.helpBox);
			Rect button = new Rect(area.xMax - 150f, area.y + 6f, 144f, 22f);
			if (GUI.Button(button, "Добавить выделенные"))
				AddTextures(Selection.objects);

			Event ev = Event.current;
			if (!area.Contains(ev.mousePosition) || (ev.type != EventType.DragUpdated && ev.type != EventType.DragPerform))
				return;
			DragAndDrop.visualMode = DragAndDropVisualMode.Copy;
			if (ev.type == EventType.DragPerform)
			{
				DragAndDrop.AcceptDrag();
				AddTextures(DragAndDrop.objectReferences);
			}
			ev.Use();
		}

		/// <summary>Новые элементы: id = имя файла; маска — файл рядом с суффиксом _glass или _mask (сами маски не добавляются).</summary>
		private void AddTextures(IEnumerable<Object> objects)
		{
			var textures = new List<Texture2D>();
			foreach (var o in objects)
			{
				if (o is Texture2D t)
					textures.Add(t);
				else if (o is DefaultAsset && AssetDatabase.IsValidFolder(AssetDatabase.GetAssetPath(o)))
					foreach (string guid in AssetDatabase.FindAssets("t:Texture2D", new[] { AssetDatabase.GetAssetPath(o) }))
						textures.Add(AssetDatabase.LoadAssetAtPath<Texture2D>(AssetDatabase.GUIDToAssetPath(guid)));
			}

			serializedObject.ApplyModifiedProperties();
			string outputFolder = TextureBundlePacker.OutputFolderOf(Bundle) + "/";
			textures.RemoveAll(t => t == null || AssetDatabase.GetAssetPath(t).StartsWith(outputFolder));
			Undo.RecordObject(Bundle, "Add textures to bundle");
			bool meters = Bundle.Entries.Exists(x => x != null && x.SizeMode == TextureSizeMode.Meters);
			int added = 0;
			foreach (var t in textures)
			{
				string path = AssetDatabase.GetAssetPath(t);
				string name = Path.GetFileNameWithoutExtension(path);
				if (name.EndsWith(MaskSuffixGlass) || name.EndsWith(MaskSuffixMask) || name.EndsWith(MaskSuffixLight))
					continue;
				if (Bundle.Entries.Exists(x => x != null && x.Source == t))
					continue;

				string dir = Path.GetDirectoryName(path)?.Replace('\\', '/');
				string ext = Path.GetExtension(path);
				var mask = AssetDatabase.LoadAssetAtPath<Texture2D>($"{dir}/{name}{MaskSuffixGlass}{ext}") ??
				           AssetDatabase.LoadAssetAtPath<Texture2D>($"{dir}/{name}{MaskSuffixMask}{ext}");
				string id = name;
				for (int n = 2; Bundle.Find(id) != null; n++)
					id = $"{name}_{n}";

				Bundle.Entries.Add(new TextureBundleEntry
				{
					Id = id,
					Source = t,
					Mask = mask,
					Mask2 = AssetDatabase.LoadAssetAtPath<Texture2D>($"{dir}/{name}{MaskSuffixLight}{ext}"),
					// В бандле «в метрах» (проёмы) — размер в метрах: задай настоящий (дверь ~0.9×2.0 м).
					SizeMode = meters ? TextureSizeMode.Meters : TextureSizeMode.Pixels,
					SizeMeters = new Vector2(1f, t.height / (float)Mathf.Max(1, t.width)),
					SizePixels = new Vector2Int(Mathf.Min(t.width, 64), Mathf.Max(1, Mathf.RoundToInt(Mathf.Min(t.width, 64) * t.height / (float)t.width))),
				});
				_expanded.Add(Bundle.Entries.Count - 1);
				added++;
			}

			if (added == 0)
				return;
			EditorUtility.SetDirty(Bundle);
			serializedObject.Update();
			if (Bundle.AutoPack)
				TextureBundlePacker.Schedule(Bundle);
		}

		// ---------- Атлас ----------

		private void DrawAtlas()
		{
			if (Bundle.Atlas == null)
			{
				EditorGUILayout.HelpBox("Атлас ещё не собран — нажми Pack.", MessageType.Info);
				return;
			}
			float size = Mathf.Min(EditorGUIUtility.currentViewWidth - 40f, 512f);
			Rect r = GUILayoutUtility.GetRect(size, size, GUILayout.Width(size), GUILayout.Height(size));
			EditorGUI.DrawTextureTransparent(r, Bundle.Atlas, ScaleMode.ScaleToFit);
			foreach (var e in Bundle.Entries)
			{
				if (e == null || e.Rect.width <= 0f) continue;
				var rr = new Rect(r.x + e.Rect.x * r.width, r.yMax - (e.Rect.y + e.Rect.height) * r.height, e.Rect.width * r.width, e.Rect.height * r.height);
				Handles.DrawSolidRectangleWithOutline(rr, Color.clear, new Color(1f, 0.8f, 0.2f, 0.8f));
			}
			EditorGUILayout.ObjectField("Цвет", Bundle.Atlas, typeof(Texture2D), false);
			if (Bundle.AtlasMask != null)
				EditorGUILayout.ObjectField("Маска", Bundle.AtlasMask, typeof(Texture2D), false);
		}

		private static Rect Fit(Rect r, int w, int h)
		{
			float s = Mathf.Min(r.width / w, r.height / h);
			return new Rect(r.x + (r.width - w * s) * 0.5f, r.y + (r.height - h * s) * 0.5f, w * s, h * s);
		}
	}
}
