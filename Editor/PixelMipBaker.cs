using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace EliotByte.PixelRender.Editor
{
	/// <summary>
	/// Пиксельные мипы: при импорте текстуры с меткой <see cref="Token"/> в userData импортёра уровни мипов
	/// перезаписываются своим алгоритмом (<see cref="PixelMipFilter"/>) вместо усреднения Unity. Каждый тексель мипа —
	/// один из настоящих пикселей исходника (без размытия и новых цветов). Исходный PNG не меняется.
	///
	/// Метка: <c>PixelMips</c> или с параметрами <c>PixelMips(detail=0.6, similar=0.06, source=Assets/…/Albedo.png)</c>:
	/// detail — насколько держаться за контрастные линии (0 — только «самый типичный» пиксель блока), similar — порог
	/// похожести цветов (Oklab), source — брать выбор пикселей из другой текстуры того же размера (маска к атласу —
	/// чтобы маска и альбедо на каждом мипе указывали на один и тот же пиксель), lines=1 — держать тонкие линии
	/// (переплёты, швы) на мипах, пока они геометрически помещаются (см. <see cref="PixelMipFilter"/>).
	/// Включить/выключить: Assets → Pixel Render → Pixel Mips (на текстурах или папках).
	/// </summary>
	public class PixelMipBaker : AssetPostprocessor
	{
		public const string Token = "PixelMips";

		// Смена версии — переимпорт всех текстур (при изменении алгоритма).
		public override uint GetVersion() => 1;

		// После остальных постпроцессоров (например, папочных правил, которые выключают мипы).
		public override int GetPostprocessOrder() => 1000;

		public struct Options
		{
			public float Detail;
			public float Similar;
			public string Source;
			public bool Lines;
		}

		public static bool HasToken(string userData) => userData != null && userData.Contains(Token);

		public static bool TryParse(string userData, out Options options)
		{
			options = new Options { Detail = 0.6f, Similar = 0.06f };
			if (!HasToken(userData))
				return false;

			int start = userData.IndexOf(Token, StringComparison.Ordinal) + Token.Length;
			if (start < userData.Length && userData[start] == '(')
			{
				int end = userData.IndexOf(')', start);
				string args = end > start ? userData.Substring(start + 1, end - start - 1) : userData.Substring(start + 1);
				foreach (string pair in args.Split(','))
				{
					int eq = pair.IndexOf('=');
					if (eq <= 0) continue;
					string key = pair.Substring(0, eq).Trim().ToLowerInvariant();
					string value = pair.Substring(eq + 1).Trim();
					switch (key)
					{
						case "detail": float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out options.Detail); break;
						case "similar": float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out options.Similar); break;
						case "source": options.Source = value; break;
						case "lines": options.Lines = value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase); break;
					}
				}
			}
			return true;
		}

		/// <summary>userData с меткой (другие данные в userData сохраняются).</summary>
		public static string AddToken(string userData, string token = Token)
		{
			if (HasToken(userData)) return userData;
			return string.IsNullOrEmpty(userData) ? token : userData + ";" + token;
		}

		/// <summary>userData без метки.</summary>
		public static string RemoveToken(string userData)
		{
			if (!HasToken(userData)) return userData;
			int start = userData.IndexOf(Token, StringComparison.Ordinal);
			int end = start + Token.Length;
			if (end < userData.Length && userData[end] == '(')
			{
				int close = userData.IndexOf(')', end);
				end = close < 0 ? userData.Length : close + 1;
			}
			string result = userData.Remove(start, end - start).Replace(";;", ";").Trim(';');
			return result;
		}

		private void OnPreprocessTexture()
		{
			var importer = (TextureImporter)assetImporter;
			if (!HasToken(importer.userData))
				return;

			// Мипы нужны, чтобы было что перезаписать; лимит мипов качества (Quality → Texture Mipmap Limit)
			// не должен срезать верхние уровни — шейдер выбирает уровень сам.
			importer.mipmapEnabled = true;
			importer.streamingMipmaps = false;
			importer.borderMipmap = false;
			importer.fadeout = false;
			importer.mipMapsPreserveCoverage = false;
			importer.ignoreMipmapLimit = true;
		}

		private void OnPostprocessTexture(Texture2D texture)
		{
			var importer = (TextureImporter)assetImporter;
			if (!TryParse(importer.userData, out Options options) || texture.mipmapCount <= 1)
				return;

			int width = texture.width, height = texture.height;
			Color[] pixels = texture.GetPixels(0);
			Color[] selection = pixels;
			bool srgb = importer.sRGBTexture;

			if (!string.IsNullOrEmpty(options.Source))
			{
				context.DependsOnSourceAsset(options.Source);
				Color[] source = LoadPng(options.Source, width, height);
				if (source != null)
				{
					selection = source;
					srgb = true;
				}
				else
					Debug.LogWarning($"[PixelMips] {assetPath}: source {options.Source} не найден или другого размера — выбор по самой текстуре.");
			}

			var settings = new PixelMipFilter.Settings
			{
				Detail = options.Detail,
				Similar = options.Similar,
				Srgb = srgb,
				Wrap = importer.wrapModeU == TextureWrapMode.Repeat || importer.wrapModeU == TextureWrapMode.Mirror,
				Lines = options.Lines,
			};
			int[][] choices = PixelMipFilter.Build(selection, width, height, settings, texture.mipmapCount);

			for (int level = 1; level < choices.Length; level++)
			{
				int[] choice = choices[level];
				var mip = new Color[choice.Length];
				for (int i = 0; i < choice.Length; i++)
					mip[i] = pixels[choice[i]];
				texture.SetPixels(mip, level);
			}
		}

		private static Color[] LoadPng(string path, int width, int height)
		{
			if (!File.Exists(path)) return null;
			var tmp = new Texture2D(2, 2, TextureFormat.RGBA32, false, true);
			try
			{
				if (!tmp.LoadImage(File.ReadAllBytes(path)) || tmp.width != width || tmp.height != height)
					return null;
				return tmp.GetPixels();
			}
			finally
			{
				UnityEngine.Object.DestroyImmediate(tmp);
			}
		}

		// ---- Меню ----

		[MenuItem("Assets/Pixel Render/Pixel Mips/Enable", false, 2000)]
		private static void Enable() => SetEnabled(true);

		[MenuItem("Assets/Pixel Render/Pixel Mips/Disable", false, 2001)]
		private static void Disable() => SetEnabled(false);

		[MenuItem("Assets/Pixel Render/Pixel Mips/Enable", true)]
		[MenuItem("Assets/Pixel Render/Pixel Mips/Disable", true)]
		private static bool HasSelection() => Selection.assetGUIDs.Length > 0;

		private static void SetEnabled(bool enabled)
		{
			var paths = new HashSet<string>();
			foreach (string guid in Selection.assetGUIDs)
			{
				string path = AssetDatabase.GUIDToAssetPath(guid);
				if (AssetDatabase.IsValidFolder(path))
				{
					foreach (string t in AssetDatabase.FindAssets("t:Texture2D", new[] { path }))
						paths.Add(AssetDatabase.GUIDToAssetPath(t));
				}
				else
					paths.Add(path);
			}

			int changed = 0;
			try
			{
				AssetDatabase.StartAssetEditing();
				foreach (string path in paths)
				{
					if (AssetImporter.GetAtPath(path) is not TextureImporter importer)
						continue;
					string userData = enabled ? AddToken(importer.userData) : RemoveToken(importer.userData);
					if (userData == importer.userData)
						continue;
					importer.userData = userData;
					if (!enabled)
						importer.mipmapEnabled = false;
					importer.SaveAndReimport();
					changed++;
				}
			}
			finally
			{
				AssetDatabase.StopAssetEditing();
			}

			Debug.Log($"[PixelMips] {(enabled ? "Включено" : "Выключено")} у текстур: {changed}.");
		}
	}

	/// <summary>
	/// Алгоритм пиксельных мипов. Уровень L строится из уровня L−1: кандидаты на тексель — пиксели, выбранные в его
	/// блоке 2×2 на предыдущем уровне (так значимые пиксели «наследуются» вниз по цепочке и мипы не скачут).
	/// Каждый кандидат оценивается по всем пикселям исходника в блоке (в Oklab + альфа):
	///   типичность — средняя разница с пикселями блока (меньше — лучше, как медоид);
	///   заметность — отличие от среднего цвета окрестности блока (линия швов, тёмный контур);
	///   заметность засчитывается, только если похожих пикселей в блоке хватает на линию (≥ 0.75 / сторона блока) —
	///   линии выживают, одиночные пиксели шума нет.
	/// Оценка = типичность − Detail × заметность. При равенстве — ближе к центру блока.
	///
	/// Lines (тонкие линии): обычная оценка всегда отдаёт блок «фону» — линия в 1 пиксель занимает 1/2, 1/4, 1/8 блока,
	/// и на 2-м мипе переплёты окон пропадают. С Lines кандидат, заметно отличный от выбранного фона, становится
	/// линией, если его пиксели пересекают блок насквозь (по вертикали или горизонтали), занимают ≤ половины блока
	/// и доля его пикселей — локальный максимум поперёк линии среди соседних блоков (сглажено вдоль линии на 3 блока).
	/// Так линия остаётся ровно в 1 тексель и не прыгает между соседними рядами; где решётка уже не помещается
	/// (ячейка меньше 2 текселей), она редеет, а не превращается в кашу.
	/// </summary>
	public static class PixelMipFilter
	{
		public struct Settings
		{
			public float Detail;
			public float Similar;
			public bool Srgb;
			public bool Wrap;
			public bool Lines;
		}

		private const int Channels = 4;

		/// <summary>Индексы пикселей исходника для каждого уровня мипов (уровень 0 — тождественный).</summary>
		public static int[][] Build(Color[] source, int width, int height, Settings settings, int levelCount)
		{
			var sizes = new Vector2Int[Math.Max(0, levelCount - 1)];
			for (int i = 0; i < sizes.Length; i++)
				sizes[i] = new Vector2Int(Math.Max(1, width >> (i + 1)), Math.Max(1, height >> (i + 1)));
			return BuildChain(source, width, height, sizes, settings);
		}

		/// <summary>
		/// Уменьшение без размытия до любого размера: цепочка размеров sizes (каждый не больше чем вдвое меньше
		/// предыдущего, например 512 → 256 → 128 → 100). result[0] — исходник (тождественно), result[i] — индексы
		/// пикселей исходника для размера sizes[i − 1].
		/// </summary>
		public static int[][] BuildChain(Color[] source, int width, int height, IReadOnlyList<Vector2Int> sizes, Settings settings)
		{
			int levelCount = sizes.Count + 1;
			float[] f = Features(source, settings.Srgb);
			var result = new int[levelCount][];
			result[0] = new int[width * height];
			for (int i = 0; i < result[0].Length; i++)
				result[0][i] = i;

			var candidates = new List<int>(4);
			var ring = new float[Channels];

			for (int level = 1; level < levelCount; level++)
			{
				int wl = Math.Max(1, sizes[level - 1].x), hl = Math.Max(1, sizes[level - 1].y);
				int wp = level > 1 ? Math.Max(1, sizes[level - 2].x) : width, hp = level > 1 ? Math.Max(1, sizes[level - 2].y) : height;
				int[] prev = result[level - 1];
				var cur = new int[wl * hl];

				for (int y = 0; y < hl; y++)
				{
					int y0 = y * height / hl, y1 = (y + 1) * height / hl;
					int py0 = y * hp / hl, py1 = Math.Max((y + 1) * hp / hl, py0 + 1);

					for (int x = 0; x < wl; x++)
					{
						int x0 = x * width / wl, x1 = (x + 1) * width / wl;
						int px0 = x * wp / wl, px1 = Math.Max((x + 1) * wp / wl, px0 + 1);
						int side = Math.Max(x1 - x0, y1 - y0);
						int count = (x1 - x0) * (y1 - y0);

						candidates.Clear();
						for (int py = py0; py < py1; py++)
						for (int px = px0; px < px1; px++)
						{
							int c = prev[px + py * wp];
							if (!candidates.Contains(c)) candidates.Add(c);
						}

						if (candidates.Count == 1)
						{
							cur[x + y * wl] = candidates[0];
							continue;
						}

						// Средний цвет окрестности (блок + поле в полблока).
						int r = Math.Max(1, side / 2);
						Array.Clear(ring, 0, Channels);
						int ringCount = 0;
						for (int sy = y0 - r; sy < y1 + r; sy++)
						{
							int ty = Wrap(sy, height, settings.Wrap);
							for (int sx = x0 - r; sx < x1 + r; sx++)
							{
								int o = (Wrap(sx, width, settings.Wrap) + ty * width) * Channels;
								for (int k = 0; k < Channels; k++) ring[k] += f[o + k];
								ringCount++;
							}
						}
						for (int k = 0; k < Channels; k++) ring[k] /= ringCount;

						float minCoverage = side > 1 ? 0.75f / side : 0f;
						float centerX = (x0 + x1) * 0.5f, centerY = (y0 + y1) * 0.5f;
						float best = float.MaxValue;
						int bestIndex = candidates[0];

						foreach (int c in candidates)
						{
							int co = c * Channels;
							float sum = 0f;
							int similar = 0;
							for (int sy = y0; sy < y1; sy++)
							for (int sx = x0; sx < x1; sx++)
							{
								float d = Distance(f, co, (sx + sy * width) * Channels);
								sum += d;
								if (d < settings.Similar) similar++;
							}

							float typical = sum / count;
							float salience = 0f;
							for (int k = 0; k < Channels; k++)
							{
								float dk = f[co + k] - ring[k];
								salience += dk * dk;
							}
							salience = Mathf.Sqrt(salience);

							float score = typical - (similar >= minCoverage * count ? settings.Detail * salience : 0f);
							float cx = c % width + 0.5f - centerX, cy = c / width + 0.5f - centerY;
							score += (cx * cx + cy * cy) * 1e-6f;

							if (score < best)
							{
								best = score;
								bestIndex = c;
							}
						}

						if (settings.Lines && side > 1)
							bestIndex = PickLine(f, width, height, wl, hl, x, y, candidates, bestIndex, settings.Similar);

						cur[x + y * wl] = bestIndex;
					}
				}

				result[level] = cur;
			}

			return result;
		}

		private const float LineEps = 0.02f;

		/// <summary>Тонкая линия в блоке (x, y) уровня wl×hl, если есть; иначе — baseIndex.</summary>
		private static int PickLine(float[] f, int width, int height, int wl, int hl, int x, int y, List<int> candidates, int baseIndex, float similarDist)
		{
			int x0 = x * width / wl, x1 = (x + 1) * width / wl;
			int y0 = y * height / hl, y1 = (y + 1) * height / hl;
			int bw = x1 - x0, bh = y1 - y0;
			if (bw <= 0 || bh <= 0)
				return baseIndex;
			float minCoverage = 0.75f / Math.Max(bw, bh);
			int pick = baseIndex;
			float bestSalience = 0f;

			// Доля пикселей блока (bx, by), похожих на c (за краем — крайний блок).
			float Coverage(int bx, int by, int c)
			{
				bx = Mathf.Clamp(bx, 0, wl - 1);
				by = Mathf.Clamp(by, 0, hl - 1);
				int ax0 = bx * width / wl, ax1 = (bx + 1) * width / wl;
				int ay0 = by * height / hl, ay1 = (by + 1) * height / hl;
				int n = 0, total = 0;
				for (int sy = ay0; sy < ay1; sy++)
				for (int sx = ax0; sx < ax1; sx++)
				{
					total++;
					if (Distance(f, c * Channels, (sx + sy * width) * Channels) < similarDist) n++;
				}
				return total > 0 ? n / (float)total : 0f;
			}

			var cols = new bool[bw];
			foreach (int c in candidates)
			{
				float salience = Distance(f, c * Channels, baseIndex * Channels);
				if (salience < 2f * similarDist || salience <= bestSalience)
					continue;

				int n = 0, rowsHit = 0, colsHit = 0;
				Array.Clear(cols, 0, bw);
				for (int sy = y0; sy < y1; sy++)
				{
					bool rowHit = false;
					for (int sx = x0; sx < x1; sx++)
					{
						if (Distance(f, c * Channels, (sx + sy * width) * Channels) >= similarDist)
							continue;
						n++;
						rowHit = true;
						cols[sx - x0] = true;
					}
					if (rowHit) rowsHit++;
				}
				foreach (bool b in cols)
					if (b) colsHit++;

				float coverage = n / (float)(bw * bh);
				if (coverage > 0.5f || coverage < minCoverage)
					continue;

				// ≥ слева/снизу и > справа/сверху: при ровной «половинке» на двух блоках линия достаётся одному.
				bool ok = false;
				if (rowsHit == bh)   // вертикальная линия: максимум по x, сглажено по y
				{
					float V(int bx) => (Coverage(bx, y - 1, c) + Coverage(bx, y, c) + Coverage(bx, y + 1, c)) / 3f;
					float v = V(x);
					ok = (x == 0 || v >= V(x - 1) - LineEps) && (x == wl - 1 || v > V(x + 1) + LineEps);
				}
				if (!ok && colsHit == bw)   // горизонтальная
				{
					float H(int by) => (Coverage(x - 1, by, c) + Coverage(x, by, c) + Coverage(x + 1, by, c)) / 3f;
					float h = H(y);
					ok = (y == 0 || h >= H(y - 1) - LineEps) && (y == hl - 1 || h > H(y + 1) + LineEps);
				}
				if (ok)
				{
					bestSalience = salience;
					pick = c;
				}
			}
			return pick;
		}

		private static int Wrap(int v, int size, bool wrap) => wrap ? ((v % size) + size) % size : Mathf.Clamp(v, 0, size - 1);

		private static float Distance(float[] f, int a, int b)
		{
			float s = 0f;
			for (int k = 0; k < Channels; k++)
			{
				float d = f[a + k] - f[b + k];
				s += d * d;
			}
			return Mathf.Sqrt(s);
		}

		/// <summary>Oklab (L, a, b) + альфа ×2 для каждого пикселя.</summary>
		private static float[] Features(Color[] pixels, bool srgb)
		{
			var f = new float[pixels.Length * Channels];
			for (int i = 0; i < pixels.Length; i++)
			{
				Color c = pixels[i];
				float r = srgb ? ToLinear(c.r) : c.r, g = srgb ? ToLinear(c.g) : c.g, b = srgb ? ToLinear(c.b) : c.b;
				float l = Cbrt(0.4122214708f * r + 0.5363325363f * g + 0.0514459929f * b);
				float m = Cbrt(0.2119034982f * r + 0.6806995451f * g + 0.1073969566f * b);
				float s = Cbrt(0.0883024619f * r + 0.2817188376f * g + 0.6299787005f * b);
				int o = i * Channels;
				f[o] = 0.2104542553f * l + 0.7936177850f * m - 0.0040720468f * s;
				f[o + 1] = 1.9779984951f * l - 2.4285922050f * m + 0.4505937099f * s;
				f[o + 2] = 0.0259040371f * l + 0.7827717662f * m - 0.8086757660f * s;
				f[o + 3] = c.a * 2f;
			}
			return f;
		}

		private static float ToLinear(float c) => c <= 0.04045f ? c / 12.92f : Mathf.Pow((c + 0.055f) / 1.055f, 2.4f);
		private static float Cbrt(float v) => v < 0f ? -Mathf.Pow(-v, 1f / 3f) : Mathf.Pow(v, 1f / 3f);
	}
}
