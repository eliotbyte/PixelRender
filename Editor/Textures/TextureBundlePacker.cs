using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace EliotByte.PixelRender.Editor
{
	/// <summary>
	/// Упаковщик бандла: запекает каждый элемент (<see cref="TextureBaker"/>), раскладывает полками в атлас
	/// (степень двойки, отступы заливаются краем элемента) и пишет PNG: цвет и, если есть маски, маску (R).
	/// Прямоугольники записываются в элементы. Атлас импортируется Point, без сжатия, с пиксельными мипами PixelRender.
	/// </summary>
	public static class TextureBundlePacker
	{
		public static bool IsPacking { get; private set; }

		/// <summary>Пиксель маски атласа: R — первая маска элемента, G — вторая.</summary>
		private static Color MaskColor(BakedTexture b, int i) =>
			new(b.Mask != null ? b.Mask[i] : 0f, b.Mask2 != null ? b.Mask2[i] : 0f, 0f, 1f);

		/// <summary>
		/// Бандл перепакован (прямоугольники элементов могли сдвинуться): потребителям, которые запекли UV из бандла
		/// в свои меши, пора пересобраться.
		/// </summary>
		public static event Action<TextureBundle> Packed;

		private struct Item
		{
			public TextureBundleEntry Entry;
			public BakedTexture Baked;
			public int X, Y;
		}

		[MenuItem("Tools/Pixel Render/Texture Bundles/Pack Selected")]
		private static void PackSelected()
		{
			foreach (var o in Selection.objects)
				if (o is TextureBundle bundle)
					Pack(bundle);
		}

		[MenuItem("Tools/Pixel Render/Texture Bundles/Pack All")]
		public static void PackAll()
		{
			foreach (string guid in AssetDatabase.FindAssets("t:" + nameof(TextureBundle)))
				if (AssetDatabase.LoadAssetAtPath<TextureBundle>(AssetDatabase.GUIDToAssetPath(guid)) is { } bundle)
					Pack(bundle);
		}

		public static bool Pack(TextureBundle bundle)
		{
			if (bundle == null || IsPacking)
				return false;
			IsPacking = true;
			bool packed;
			try
			{
				packed = PackInternal(bundle);
			}
			finally
			{
				IsPacking = false;
			}
			if (packed)
				Packed?.Invoke(bundle);
			return packed;
		}

		private static bool PackInternal(TextureBundle bundle)
		{
			var items = new List<Item>();
			bool anyMask = false;
			foreach (var e in bundle.Entries)
			{
				if (e == null || e.Source == null)
					continue;
				var baked = TextureBaker.Bake(bundle, e);
				if (baked == null)
				{
					Debug.LogWarning($"[TextureBundle] {bundle.name}: не удалось прочитать исходник {e.Id}.", bundle);
					continue;
				}
				anyMask |= baked.Mask != null || baked.Mask2 != null;
				items.Add(new Item { Entry = e, Baked = baked });
			}

			if (items.Count == 0)
			{
				Debug.LogWarning($"[TextureBundle] {bundle.name}: нет элементов с исходниками.", bundle);
				return false;
			}

			if (bundle.Kind == TextureBundleKind.Separate)
				return PackSeparate(bundle, items);
			if (bundle.Kind == TextureBundleKind.TiledAtlas)
				return PackTiled(bundle, items);

			int pad = Mathf.Max(0, bundle.Padding);
			int size = ShelfPack(items, pad, Mathf.Max(64, bundle.MaxAtlasSize), out bool fits);
			if (!fits)
				Debug.LogWarning($"[TextureBundle] {bundle.name}: не влезло в {bundle.MaxAtlasSize}px — уменьши плотность/размеры или увеличь Max Atlas Size.", bundle);

			var atlas = new Color[size * size];
			var mask = anyMask ? new Color[size * size] : null;
			for (int i = 0; i < atlas.Length; i++)
			{
				atlas[i] = new Color(0f, 0f, 0f, 0f);
				if (mask != null) mask[i] = Color.black;
			}

			foreach (var it in items)
			{
				BakedTexture b = it.Baked;
				// Блит + «выдавливание» краёв в отступ (на стыках и на мипах — свои пиксели, а не соседа).
				for (int y = -pad; y < b.Height + pad; y++)
				for (int x = -pad; x < b.Width + pad; x++)
				{
					int dx = it.X + x, dy = it.Y + y;
					if (dx < 0 || dy < 0 || dx >= size || dy >= size)
						continue;
					int sx = Mathf.Clamp(x, 0, b.Width - 1), sy = Mathf.Clamp(y, 0, b.Height - 1);
					atlas[dx + dy * size] = b.Pixels[sx + sy * b.Width];
					if (mask != null && (b.Mask != null || b.Mask2 != null))
						mask[dx + dy * size] = MaskColor(b, sx + sy * b.Width);
				}

				it.Entry.Rect = new Rect(it.X / (float)size, it.Y / (float)size, b.Width / (float)size, b.Height / (float)size);
				it.Entry.PackedPixels = new Vector2Int(b.Width, b.Height);
			}

			string folder = OutputFolderOf(bundle);
			EnsureFolder(folder);
			string atlasPath = $"{folder}/{bundle.FileName}.png";
			string maskPath = $"{folder}/{bundle.FileName}_Mask.png";
			WritePng(atlasPath, atlas, size);
			if (mask != null)
				WritePng(maskPath, mask, size);

			AssetDatabase.ImportAsset(atlasPath, ImportAssetOptions.ForceUpdate);
			ConfigureImporter(atlasPath, srgb: true, MipsOf(bundle), TextureWrapMode.Clamp);
			bundle.Atlas = AssetDatabase.LoadAssetAtPath<Texture2D>(atlasPath);

			if (mask != null)
			{
				AssetDatabase.ImportAsset(maskPath, ImportAssetOptions.ForceUpdate);
				// Мипы маски — по выбору пикселей атласа: маска на каждом мипе там же, где цвет.
				ConfigureImporter(maskPath, srgb: false, MaskMipsOf(bundle, atlasPath), TextureWrapMode.Clamp);
				bundle.AtlasMask = AssetDatabase.LoadAssetAtPath<Texture2D>(maskPath);
			}
			else
				bundle.AtlasMask = null;

			CleanStale(bundle, folder, atlasPath, mask != null ? maskPath : null);
			EditorUtility.SetDirty(bundle);
			AssetDatabase.SaveAssetIfDirty(bundle);
			Debug.Log($"[TextureBundle] {bundle.name}: атлас {size}×{size}, элементов {items.Count} → {atlasPath}", bundle);
			return true;
		}

		/// <summary>Полочная упаковка по убыванию высоты. Возвращает размер атласа (степень двойки).</summary>
		private static int ShelfPack(List<Item> items, int pad, int maxSize, out bool fits)
		{
			items.Sort((a, b) => b.Baked.Height != a.Baked.Height
				? b.Baked.Height.CompareTo(a.Baked.Height)
				: string.CompareOrdinal(a.Entry.Id, b.Entry.Id));

			for (int size = 64; size <= maxSize; size *= 2)
			{
				int x = pad, y = pad, shelf = 0;
				bool ok = true;
				for (int i = 0; i < items.Count; i++)
				{
					var it = items[i];
					int w = it.Baked.Width, h = it.Baked.Height;
					if (x + w + pad > size)
					{
						x = pad;
						y += shelf + pad * 2;
						shelf = 0;
					}
					if (y + h + pad > size || w + pad * 2 > size)
					{
						ok = false;
						break;
					}
					it.X = x;
					it.Y = y;
					items[i] = it;
					x += w + pad * 2;
					shelf = Mathf.Max(shelf, h);
				}
				if (ok)
				{
					fits = true;
					return size;
				}
			}

			fits = false;
			return maxSize;
		}

		private static void WritePng(string path, Color[] pixels, int size) => WritePng(path, pixels, size, size);

		private static void WritePng(string path, Color[] pixels, int width, int height)
		{
			var tex = new Texture2D(width, height, TextureFormat.RGBA32, false, false);
			tex.SetPixels(pixels);
			tex.Apply();
			File.WriteAllBytes(path, tex.EncodeToPNG());
			UnityEngine.Object.DestroyImmediate(tex);
		}

		/// <summary>Привязки: материал.слой ← атлас + прямоугольник элемента, включает Atlas Layers.</summary>
		public static void ApplyBindings(TextureBundle bundle)
		{
			if (bundle.Atlas == null || bundle.Bindings == null)
				return;
			foreach (var b in bundle.Bindings)
			{
				if (b?.Material == null || string.IsNullOrEmpty(b.Id))
					continue;
				Vector4 rect = bundle.RectOf(b.Id);
				if (rect == Vector4.zero)
				{
					Debug.LogWarning($"[TextureBundle] {bundle.name}: привязка {b.Material.name}.Layer{b.Layer} — нет элемента «{b.Id}».", bundle);
					continue;
				}
				int layer = Mathf.Clamp(b.Layer, 0, 3);
				b.Material.SetTexture($"_Layer{layer}", bundle.Atlas);
				b.Material.SetVector($"_LayerRect{layer}", rect);
				b.Material.SetFloat("_AtlasLayers", 1f);
				EditorUtility.SetDirty(b.Material);
			}
		}

		/// <summary>
		/// Удаляет из папки результата то, что этот бандл писал раньше, но теперь не пишет (сменили вид бандла: атлас ↔
		/// отдельные текстуры): &lt;id&gt;.png / &lt;id&gt;_Mask.png элементов и &lt;имя&gt;.png / &lt;имя&gt;_Mask.png атласа.
		/// Другие файлы в папке и исходники не трогаются.
		/// </summary>
		private static void CleanStale(TextureBundle bundle, string folder, params string[] keep)
		{
			var keepSet = new HashSet<string>(keep);
			var names = new HashSet<string> { bundle.FileName };
			foreach (var e in bundle.Entries)
				if (e != null && !string.IsNullOrWhiteSpace(e.Id))
					names.Add(e.Id.Trim());
			var candidates = new HashSet<string>();
			foreach (string n in names)
			{
				candidates.Add($"{folder}/{n}.png");
				candidates.Add($"{folder}/{n}_Mask.png");
			}
			// Исходники не трогаем никогда (на случай, если папку результата указали прямо на папку исходников).
			foreach (var e in bundle.Entries)
			{
				if (e?.Source != null) keepSet.Add(AssetDatabase.GetAssetPath(e.Source));
				if (e?.Mask != null) keepSet.Add(AssetDatabase.GetAssetPath(e.Mask));
				if (e?.Mask2 != null) keepSet.Add(AssetDatabase.GetAssetPath(e.Mask2));
			}

			foreach (string path in candidates)
			{
				if (keepSet.Contains(path) || AssetDatabase.LoadAssetAtPath<Texture2D>(path) == null)
					continue;
				if (AssetDatabase.DeleteAsset(path))
					Debug.Log($"[TextureBundle] {bundle.name}: удалён устаревший {path}", bundle);
			}
		}

		/// <summary>Папка результата: OutputFolder или Baked рядом с ассетом бандла.</summary>
		public static string OutputFolderOf(TextureBundle bundle)
		{
			if (!string.IsNullOrWhiteSpace(bundle.OutputFolder))
				return bundle.OutputFolder.Trim().TrimEnd('/');
			string dir = Path.GetDirectoryName(AssetDatabase.GetAssetPath(bundle))?.Replace('\\', '/');
			return string.IsNullOrEmpty(dir) ? "Assets/Baked" : dir + "/Baked";
		}

		/// <summary>
		/// «Атлас с повтором»: каждый элемент занимает блок степени двойки (размер, округлённый вверх), выровненный по своему
		/// размеру; блок заполнен повтором элемента — на мипах тексель элемента берёт только его же пиксели, и стык повтора
		/// остаётся бесшовным. Прямоугольник элемента (без дополнения) — в Rect.
		/// </summary>
		private static bool PackTiled(TextureBundle bundle, List<Item> items)
		{
			items.Sort((a, b) =>
			{
				int ha = Mathf.NextPowerOfTwo(a.Baked.Height), hb = Mathf.NextPowerOfTwo(b.Baked.Height);
				if (ha != hb) return hb.CompareTo(ha);
				int wa = Mathf.NextPowerOfTwo(a.Baked.Width), wb = Mathf.NextPowerOfTwo(b.Baked.Width);
				if (wa != wb) return wb.CompareTo(wa);
				return string.CompareOrdinal(a.Entry.Id, b.Entry.Id);
			});

			int size = TiledLayout(items, Mathf.Max(16, bundle.MaxAtlasSize), out bool fits);
			if (!fits)
				Debug.LogWarning($"[TextureBundle] {bundle.name}: не влезло в {bundle.MaxAtlasSize}px — увеличь Max Atlas Size.", bundle);

			var atlas = new Color[size * size];
			bool anyMask = items.Exists(it => it.Baked.Mask != null || it.Baked.Mask2 != null);
			var mask = anyMask ? new Color[size * size] : null;
			foreach (var it in items)
			{
				BakedTexture b = it.Baked;
				int pw = Mathf.NextPowerOfTwo(b.Width), ph = Mathf.NextPowerOfTwo(b.Height);
				for (int y = 0; y < ph; y++)
				for (int x = 0; x < pw; x++)
				{
					int dx = it.X + x, dy = it.Y + y;
					if (dx < size && dy < size)
					{
						int si = x % b.Width + y % b.Height * b.Width;
						atlas[dx + dy * size] = b.Pixels[si];
						if (mask != null)
							mask[dx + dy * size] = b.Mask != null || b.Mask2 != null ? MaskColor(b, si) : new Color(0f, 0f, 0f, 1f);
					}
				}
				it.Entry.Rect = new Rect(it.X / (float)size, it.Y / (float)size, b.Width / (float)size, b.Height / (float)size);
				it.Entry.PackedPixels = new Vector2Int(b.Width, b.Height);
				it.Entry.Output = null;
				it.Entry.OutputMask = null;
			}

			string folder = OutputFolderOf(bundle);
			EnsureFolder(folder);
			string atlasPath = $"{folder}/{bundle.FileName}.png";
			string maskPath = $"{folder}/{bundle.FileName}_Mask.png";
			WritePng(atlasPath, atlas, size);
			if (mask != null)
				WritePng(maskPath, mask, size);
			AssetDatabase.ImportAsset(atlasPath, ImportAssetOptions.ForceUpdate);
			ConfigureImporter(atlasPath, srgb: true, MipsOf(bundle), TextureWrapMode.Repeat);
			bundle.Atlas = AssetDatabase.LoadAssetAtPath<Texture2D>(atlasPath);
			if (mask != null)
			{
				AssetDatabase.ImportAsset(maskPath, ImportAssetOptions.ForceUpdate);
				// Мипы маски — по выбору пикселей атласа (как у обычного атласа), повтор — как у атласа.
				ConfigureImporter(maskPath, srgb: false, MaskMipsOf(bundle, atlasPath), TextureWrapMode.Repeat);
				bundle.AtlasMask = AssetDatabase.LoadAssetAtPath<Texture2D>(maskPath);
			}
			else
				bundle.AtlasMask = null;

			CleanStale(bundle, folder, atlasPath, mask != null ? maskPath : null);
			ApplyBindings(bundle);
			EditorUtility.SetDirty(bundle);
			AssetDatabase.SaveAssetIfDirty(bundle);
			Debug.Log($"[TextureBundle] {bundle.name}: атлас с повтором {size}×{size}, элементов {items.Count} → {atlasPath}", bundle);
			return true;
		}

		/// <summary>Полки, каждый блок выровнен по своему размеру (степени двойки). Элементы отсортированы по убыванию.</summary>
		private static int TiledLayout(List<Item> items, int maxSize, out bool fits)
		{
			for (int size = 16; size <= maxSize; size *= 2)
			{
				int x = 0, y = 0, shelf = 0;
				bool ok = true;
				for (int i = 0; i < items.Count; i++)
				{
					var it = items[i];
					int pw = Mathf.NextPowerOfTwo(it.Baked.Width), ph = Mathf.NextPowerOfTwo(it.Baked.Height);
					x = (x + pw - 1) / pw * pw;
					if (x + pw > size)
					{
						x = 0;
						y += shelf;
						shelf = 0;
					}
					y = (y + ph - 1) / ph * ph;
					if (y + ph > size || pw > size)
					{
						ok = false;
						break;
					}
					it.X = x;
					it.Y = y;
					items[i] = it;
					x += pw;
					shelf = Mathf.Max(shelf, ph);
				}
				if (ok)
				{
					fits = true;
					return size;
				}
			}
			fits = false;
			return maxSize;
		}

		/// <summary>«Отдельные текстуры»: каждый элемент — свой файл &lt;id&gt;.png (и &lt;id&gt;_Mask.png) с повтором.</summary>
		private static bool PackSeparate(TextureBundle bundle, List<Item> items)
		{
			string folder = OutputFolderOf(bundle);
			EnsureFolder(folder);
			var written = new List<(Item item, string path, string maskPath)>();

			try
			{
				AssetDatabase.StartAssetEditing();
				foreach (var it in items)
				{
					BakedTexture b = it.Baked;
					string id = string.IsNullOrWhiteSpace(it.Entry.Id) ? it.Entry.Source.name : it.Entry.Id.Trim();
					string path = $"{folder}/{id}.png";
					WritePng(path, b.Pixels, b.Width, b.Height);
					string maskPath = null;
					if (b.Mask != null || b.Mask2 != null)
					{
						maskPath = $"{folder}/{id}_Mask.png";
						var m = new Color[b.Width * b.Height];
						for (int i = 0; i < m.Length; i++) m[i] = MaskColor(b, i);
						WritePng(maskPath, m, b.Width, b.Height);
					}
					written.Add((it, path, maskPath));
				}
			}
			finally
			{
				AssetDatabase.StopAssetEditing();
			}

			foreach (var (it, path, maskPath) in written)
			{
				AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
				ConfigureImporter(path, srgb: true, MipsOf(bundle), TextureWrapMode.Repeat);
				it.Entry.Output = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
				if (maskPath != null)
				{
					AssetDatabase.ImportAsset(maskPath, ImportAssetOptions.ForceUpdate);
					ConfigureImporter(maskPath, srgb: false, MaskMipsOf(bundle, path), TextureWrapMode.Repeat);
					it.Entry.OutputMask = AssetDatabase.LoadAssetAtPath<Texture2D>(maskPath);
				}
				else
					it.Entry.OutputMask = null;
				it.Entry.Rect = new Rect(0f, 0f, 1f, 1f);
				it.Entry.PackedPixels = new Vector2Int(it.Baked.Width, it.Baked.Height);
			}

			bundle.Atlas = null;
			bundle.AtlasMask = null;
			var keep = new List<string>();
			foreach (var (_, path, maskPath) in written) { keep.Add(path); if (maskPath != null) keep.Add(maskPath); }
			CleanStale(bundle, folder, keep.ToArray());
			EditorUtility.SetDirty(bundle);
			AssetDatabase.SaveAssetIfDirty(bundle);
			Debug.Log($"[TextureBundle] {bundle.name}: {items.Count} текстур → {folder}", bundle);
			return true;
		}

		/// <summary>Метка пиксельных мипов цвета.</summary>
		private static string MipsOf(TextureBundle bundle) => bundle.MipLines ? "PixelMips(lines=1)" : "PixelMips";

		/// <summary>
		/// Метка мипов маски: обычно — выбор пикселей цвета (маска там же, где цвет). С MipLines — свои мипы с линиями:
		/// по выбору цвета маска теряет переплёты (рама и стекло в цвете различаются слабее, чем 0/1 в маске).
		/// </summary>
		private static string MaskMipsOf(TextureBundle bundle, string colorPath) =>
			bundle.MipLines ? "PixelMips(lines=1)" : $"PixelMips(source={colorPath})";

		private static void ConfigureImporter(string path, bool srgb, string userData, TextureWrapMode wrap)
		{
			if (AssetImporter.GetAtPath(path) is not TextureImporter importer)
				return;
			importer.textureType = TextureImporterType.Default;
			importer.sRGBTexture = srgb;
			importer.alphaIsTransparency = false;
			importer.filterMode = FilterMode.Point;
			importer.wrapMode = wrap;
			importer.mipmapEnabled = true;
			importer.userData = userData;   // пиксельные мипы PixelRender (PixelMipBaker)
			importer.npotScale = TextureImporterNPOTScale.None;
			importer.textureCompression = TextureImporterCompression.Uncompressed;
			importer.maxTextureSize = 4096;
			// Настройки платформы по умолчанию (и пресеты) могут держать свой предел (512) — атлас тогда ужимается при
			// импорте. Поднимаем и его, и Standalone.
			var platform = importer.GetDefaultPlatformTextureSettings();
			platform.maxTextureSize = 4096;
			platform.textureCompression = TextureImporterCompression.Uncompressed;
			importer.SetPlatformTextureSettings(platform);
			var standalone = importer.GetPlatformTextureSettings("Standalone");
			if (standalone.overridden)
			{
				standalone.maxTextureSize = 4096;
				importer.SetPlatformTextureSettings(standalone);
			}
			importer.SaveAndReimport();
		}

		private static void EnsureFolder(string folder)
		{
			if (AssetDatabase.IsValidFolder(folder))
				return;
			string parent = Path.GetDirectoryName(folder)?.Replace('\\', '/');
			if (!string.IsNullOrEmpty(parent))
				EnsureFolder(parent);
			AssetDatabase.CreateFolder(parent, Path.GetFileName(folder));
		}

		// ---------- Автосборка ----------

		private static readonly HashSet<TextureBundle> Scheduled = new();
		private static double _scheduledAt;

		/// <summary>Собрать бандл через delay секунд после последнего изменения (для правок в инспекторе).</summary>
		public static void Schedule(TextureBundle bundle, double delay = 0.6)
		{
			if (bundle == null) return;
			if (Scheduled.Count == 0)
				EditorApplication.update += Tick;
			Scheduled.Add(bundle);
			_scheduledAt = EditorApplication.timeSinceStartup + delay;
		}

		private static void Tick()
		{
			if (EditorApplication.timeSinceStartup < _scheduledAt || EditorApplication.isCompiling || EditorApplication.isUpdating)
				return;
			EditorApplication.update -= Tick;
			var bundles = new List<TextureBundle>(Scheduled);
			Scheduled.Clear();
			foreach (var b in bundles)
				if (b != null)
					Pack(b);
		}
	}

	/// <summary>Исходник изменился (перерисовал в Photoshop, заменил файл) — бандлы с AutoPack пересобираются.</summary>
	internal class TextureBundleSourceWatcher : AssetPostprocessor
	{
		private static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
		{
			if (TextureBundlePacker.IsPacking || imported.Length + moved.Length == 0)
				return;

			var changed = new HashSet<string>(imported);
			changed.UnionWith(moved);
			bool anyTexture = false;
			foreach (string p in changed)
				if (AssetImporter.GetAtPath(p) is TextureImporter) { anyTexture = true; break; }
			if (!anyTexture)
				return;

			foreach (string guid in AssetDatabase.FindAssets("t:" + nameof(TextureBundle)))
			{
				var bundle = AssetDatabase.LoadAssetAtPath<TextureBundle>(AssetDatabase.GUIDToAssetPath(guid));
				if (bundle == null || !bundle.AutoPack)
					continue;
				foreach (var e in bundle.Entries)
				{
					if (e == null) continue;
					if ((e.Source != null && changed.Contains(AssetDatabase.GetAssetPath(e.Source))) ||
					    (e.Mask != null && changed.Contains(AssetDatabase.GetAssetPath(e.Mask))) ||
					    (e.Mask2 != null && changed.Contains(AssetDatabase.GetAssetPath(e.Mask2))))
					{
						TextureBundlePacker.Schedule(bundle, 0.2);
						break;
					}
				}
			}
		}
	}
}
