using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace EliotByte.PixelRender.Editor
{
	/// <summary>Результат запекания одного элемента бандла.</summary>
	public sealed class BakedTexture
	{
		public int Width, Height;
		public int SourceWidth, SourceHeight;
		public Color[] Pixels;   // RGBA, альфа 0/1 при вырезе
		public float[] Mask;     // null — маски нет (канал R маски атласа)
		public float[] Mask2;    // null — второй маски нет (канал G)
		public Color[] Palette;  // null — без палитры
		public int UniqueColors;
		public bool HasAlpha;
	}

	/// <summary>
	/// Запекание исходника в стиле PS1: размер → уменьшение (Smart / Nearest / Box) → вырез по альфе →
	/// яркость/контраст/насыщенность → глубина цвета (24 / 15 бит / палитра) с дизерингом.
	/// Исходник читается из файла напрямую (минуя настройки импорта и maxTextureSize) и не меняется.
	/// </summary>
	public static class TextureBaker
	{
		// PS1: матрица дизеринга GPU (смещения в единицах 8-битного канала, перед отбрасыванием 3 младших бит).
		private static readonly int[] Ps1Dither = { -4, 0, -3, 1, 2, -2, 3, -1, -3, 1, -4, 0, 3, -1, 2, -2 };

		public static Vector2Int TargetSize(TextureBundle bundle, TextureBundleEntry e, int sourceWidth, int sourceHeight)
		{
			Vector2Int size = e.SizeMode switch
			{
				TextureSizeMode.Pixels => e.SizePixels,
				TextureSizeMode.SourceScale => new Vector2Int(Mathf.RoundToInt(sourceWidth * e.SourceScale), Mathf.RoundToInt(sourceHeight * e.SourceScale)),
				_ => new Vector2Int(Mathf.RoundToInt(e.SizeMeters.x * bundle.TexelsPerMeter), Mathf.RoundToInt(e.SizeMeters.y * bundle.TexelsPerMeter)),
			};
			return new Vector2Int(Mathf.Clamp(size.x, 1, 4096), Mathf.Clamp(size.y, 1, 4096));
		}

		public static BakedTexture Bake(TextureBundle bundle, TextureBundleEntry e)
		{
			if (bundle == null || e == null || e.Source == null)
				return null;
			Color[] src = LoadPixels(e.Source, out int sw, out int sh);
			if (src == null)
				return null;

			TextureBakeSettings s = bundle.SettingsOf(e);
			Vector2Int size = TargetSize(bundle, e, sw, sh);
			int tw = size.x, th = size.y;

			// 1. Уменьшение: карта «пиксель результата → пиксель исходника» (Smart, Nearest) или усреднение (Box).
			int[] map = null;
			Color[] px;
			if (s.Resample == TextureResample.Box && tw <= sw && th <= sh)
				px = BoxResample(src, sw, sh, tw, th);
			else
			{
				map = s.Resample == TextureResample.Smart && tw <= sw && th <= sh
					? SmartMap(src, sw, sh, tw, th, s.Detail, bundle.Kind != TextureBundleKind.Atlas)
					: NearestMap(sw, sh, tw, th);
				px = new Color[map.Length];
				for (int i = 0; i < map.Length; i++)
					px[i] = src[map[i]];
			}

			// 2. Маска (0/1): при Smart — те же пиксели, что у цвета; при Box — покрытие с сохранением переплётов.
			float[] BakeMask(Texture2D source)
			{
				if (source == null)
					return null;
				Color[] msrc = LoadPixels(source, out int mw, out int mh);
				if (msrc == null)
					return null;
				var result = new float[tw * th];
				// Smart/Nearest и маска того же размера — ровно те пиксели, что выбраны для цвета.
				// Иначе (Box, маска другого размера) при уменьшении — покрытие с сохранением тонких линий: точечная
				// выборка просто «промахивается» мимо переплёта тоньше текселя, и он пропадает.
				if (map != null && mw == sw && mh == sh)
				{
					for (int i = 0; i < result.Length; i++)
						result[i] = msrc[map[i]].r >= 0.5f ? 1f : 0f;
				}
				else if (tw <= mw && th <= mh && s.Resample != TextureResample.Nearest)
					result = MaskCoverage(msrc, mw, mh, tw, th);
				else
				{
					int[] mmap = NearestMap(mw, mh, tw, th);
					for (int i = 0; i < result.Length; i++)
						result[i] = msrc[mmap[i]].r >= 0.5f ? 1f : 0f;
				}
				return result;
			}
			float[] mask = BakeMask(e.Mask);
			float[] mask2 = BakeMask(e.Mask2);

			// 3. Вырез по альфе и цветокоррекция.
			bool hasAlpha = false;
			for (int i = 0; i < px.Length; i++)
			{
				Color c = px[i];
				c.a = s.AlphaCutoff > 0f ? (c.a >= s.AlphaCutoff ? 1f : 0f) : 1f;
				hasAlpha |= c.a < 0.5f;
				c = Adjust(c, s);
				px[i] = c;
			}

			// 4. Глубина цвета.
			Color[] palette = null;
			switch (s.ColorDepth)
			{
				case TextureColorDepth.Full24:
					for (int i = 0; i < px.Length; i++)
						px[i] = To8Bit(px[i]);
					break;
				case TextureColorDepth.Rgb15:
					for (int i = 0; i < px.Length; i++)
						px[i] = To15Bit(px[i], s.Dither == TextureDither.Ps1Ordered ? Ps1Dither[(i % tw & 3) + (i / tw & 3) * 4] : 0);
					break;
				default:
					palette = BuildPalette(px, s.PaletteColors);
					for (int i = 0; i < px.Length; i++)
					{
						if (px[i].a < 0.5f) { px[i] = new Color(0f, 0f, 0f, 0f); continue; }
						Color c = px[i];
						if (s.Dither == TextureDither.Ps1Ordered)
						{
							float d = Ps1Dither[(i % tw & 3) + (i / tw & 3) * 4] * 2f / 255f;
							c = new Color(Mathf.Clamp01(c.r + d), Mathf.Clamp01(c.g + d), Mathf.Clamp01(c.b + d), 1f);
						}
						px[i] = Nearest(palette, c);
					}
					break;
			}

			var unique = new HashSet<int>();
			foreach (Color c in px)
				if (c.a >= 0.5f)
					unique.Add(Mathf.RoundToInt(c.r * 255f) << 16 | Mathf.RoundToInt(c.g * 255f) << 8 | Mathf.RoundToInt(c.b * 255f));

			return new BakedTexture
			{
				Width = tw, Height = th, SourceWidth = sw, SourceHeight = sh,
				Pixels = px, Mask = mask, Mask2 = mask2, Palette = palette, UniqueColors = unique.Count, HasAlpha = hasAlpha,
			};
		}

		// ---------- Уменьшение ----------

		/// <summary>Smart: цепочка уменьшений не больше чем вдвое за шаг, на каждом — выбор настоящего пикселя (PixelMipFilter).</summary>
		private static int[] SmartMap(Color[] src, int sw, int sh, int tw, int th, float detail, bool wrap)
		{
			var sizes = new List<Vector2Int>();
			var cur = new Vector2Int(sw, sh);
			while (cur.x != tw || cur.y != th)
			{
				cur = new Vector2Int(Math.Max(tw, cur.x / 2), Math.Max(th, cur.y / 2));
				sizes.Add(cur);
			}
			if (sizes.Count == 0)
				return NearestMap(sw, sh, tw, th);

			var settings = new PixelMipFilter.Settings { Detail = detail, Similar = 0.06f, Srgb = true, Wrap = wrap };
			int[][] chain = PixelMipFilter.BuildChain(src, sw, sh, sizes, settings);
			return chain[chain.Length - 1];
		}

		private static int[] NearestMap(int sw, int sh, int tw, int th)
		{
			var map = new int[tw * th];
			for (int y = 0; y < th; y++)
			{
				int sy = Mathf.Min(sh - 1, (int)((y + 0.5f) * sh / th));
				for (int x = 0; x < tw; x++)
					map[x + y * tw] = Mathf.Min(sw - 1, (int)((x + 0.5f) * sw / tw)) + sy * sw;
			}
			return map;
		}

		/// <summary>
		/// Уменьшение маски (0/1) без потери переплётов. Доля «белого» в каждом текселе (усреднение по площади), порог 0.5.
		/// Потом тонкие чёрные линии: если в белом текселе заметная доля чёрного (≥ ThinLine) и он — локальный максимум
		/// этой доли поперёк линии, он становится чёрным. Так переплёт тоньше текселя, попавший на стык двух текселей
		/// (по ~40% в каждом — порог его съедает), остаётся ровно в 1 пиксель. Долю сглаживаем вдоль линии (3 текселя),
		/// чтобы при «ничьей» линия не прыгала между соседними рядами.
		/// </summary>
		private static float[] MaskCoverage(Color[] src, int sw, int sh, int w, int h)
		{
			const float ThinLine = 0.2f;
			var white = new float[w * h];
			for (int y = 0; y < h; y++)
			for (int x = 0; x < w; x++)
			{
				float x0 = x * sw / (float)w, x1 = (x + 1) * sw / (float)w;
				float y0 = y * sh / (float)h, y1 = (y + 1) * sh / (float)h;
				int ix0 = Mathf.FloorToInt(x0), ix1 = Mathf.Max(ix0 + 1, Mathf.CeilToInt(x1));
				int iy0 = Mathf.FloorToInt(y0), iy1 = Mathf.Max(iy0 + 1, Mathf.CeilToInt(y1));
				float sum = 0f, area = 0f;
				for (int sy = iy0; sy < iy1 && sy < sh; sy++)
				for (int sx = ix0; sx < ix1 && sx < sw; sx++)
				{
					float a = Mathf.Max(0f, Mathf.Min(x1, sx + 1) - Mathf.Max(x0, sx)) * Mathf.Max(0f, Mathf.Min(y1, sy + 1) - Mathf.Max(y0, sy));
					if (a <= 0f) continue;
					sum += a * (src[sx + sy * sw].r >= 0.5f ? 1f : 0f);
					area += a;
				}
				white[x + y * w] = area > 0f ? sum / area : 0f;
			}

			var result = new float[w * h];
			for (int i = 0; i < result.Length; i++)
				result[i] = white[i] >= 0.5f ? 1f : 0f;

			const float Eps = 0.02f;
			float Black(int x, int y) => 1f - white[Mathf.Clamp(x, 0, w - 1) + Mathf.Clamp(y, 0, h - 1) * w];
			float AlongV(int x, int y) => (Black(x, y - 1) + Black(x, y) + Black(x, y + 1)) / 3f;   // вертикальная линия
			float AlongH(int x, int y) => (Black(x - 1, y) + Black(x, y) + Black(x + 1, y)) / 3f;   // горизонтальная
			for (int y = 0; y < h; y++)
			for (int x = 0; x < w; x++)
			{
				int i = x + y * w;
				if (result[i] < 0.5f || 1f - white[i] < ThinLine)
					continue;
				float v = AlongV(x, y), hz = AlongH(x, y);
				// ≥ слева/снизу и > справа/сверху: при ровной «половинке» линия достаётся одному текселю.
				bool vertical = (x == 0 || v >= AlongV(x - 1, y) - Eps) && (x == w - 1 || v > AlongV(x + 1, y) + Eps);
				bool horizontal = (y == 0 || hz >= AlongH(x, y - 1) - Eps) && (y == h - 1 || hz > AlongH(x, y + 1) + Eps);
				if (vertical || horizontal)
					result[i] = 0f;
			}
			return result;
		}

		/// <summary>Усреднение по площади с весом альфы (края выреза не темнеют).</summary>
		private static Color[] BoxResample(Color[] px, int sw, int sh, int w, int h)
		{
			var result = new Color[w * h];
			for (int y = 0; y < h; y++)
			for (int x = 0; x < w; x++)
			{
				float x0 = x * sw / (float)w, x1 = (x + 1) * sw / (float)w;
				float y0 = y * sh / (float)h, y1 = (y + 1) * sh / (float)h;
				int ix0 = Mathf.FloorToInt(x0), ix1 = Mathf.Max(ix0 + 1, Mathf.CeilToInt(x1));
				int iy0 = Mathf.FloorToInt(y0), iy1 = Mathf.Max(iy0 + 1, Mathf.CeilToInt(y1));
				Color sum = Color.clear;
				float wsum = 0f, area = 0f;
				for (int sy = iy0; sy < iy1 && sy < sh; sy++)
				for (int sx = ix0; sx < ix1 && sx < sw; sx++)
				{
					float a = Mathf.Max(0f, Mathf.Min(x1, sx + 1) - Mathf.Max(x0, sx)) * Mathf.Max(0f, Mathf.Min(y1, sy + 1) - Mathf.Max(y0, sy));
					if (a <= 0f) continue;
					Color c = px[sx + sy * sw];
					sum += c * (a * c.a);
					wsum += a * c.a;
					area += a;
				}
				Color o = wsum > 1e-6f ? sum / wsum : Color.clear;
				o.a = area > 0f ? wsum / area : 0f;
				result[x + y * w] = o;
			}
			return result;
		}

		// ---------- Цвет ----------

		private static Color Adjust(Color c, TextureBakeSettings s)
		{
			if (Mathf.Approximately(s.Contrast, 1f) && Mathf.Approximately(s.Brightness, 0f) && Mathf.Approximately(s.Saturation, 1f))
				return c;
			float luma = c.r * 0.299f + c.g * 0.587f + c.b * 0.114f;
			Color o = Color.Lerp(new Color(luma, luma, luma, c.a), c, s.Saturation);
			float F(float v) => Mathf.Clamp01((v - 0.5f) * s.Contrast + 0.5f + s.Brightness);
			return new Color(F(o.r), F(o.g), F(o.b), c.a);
		}

		private static Color To8Bit(Color c) =>
			new(Mathf.Round(Mathf.Clamp01(c.r) * 255f) / 255f, Mathf.Round(Mathf.Clamp01(c.g) * 255f) / 255f, Mathf.Round(Mathf.Clamp01(c.b) * 255f) / 255f, c.a);

		/// <summary>5:5:5 как на PS1 (с дизерингом — смещение в 8-битных единицах до отбрасывания младших бит).</summary>
		public static Color To15Bit(Color c, int dither = 0)
		{
			float Q(float v)
			{
				int v8 = Mathf.Clamp(Mathf.RoundToInt(Mathf.Clamp01(v) * 255f) + dither, 0, 255);
				int v5 = dither != 0 ? v8 >> 3 : Mathf.RoundToInt(v8 / 255f * 31f);
				return v5 / 31f;
			}
			return new Color(Q(c.r), Q(c.g), Q(c.b), c.a);
		}

		/// <summary>Палитра на count цветов: median cut в Oklab + уточнение k-means; цвета палитры — 15-битные (CLUT PS1).</summary>
		private static Color[] BuildPalette(Color[] px, int count)
		{
			var weights = new Dictionary<int, int>();
			foreach (Color c in px)
			{
				if (c.a < 0.5f) continue;
				int key = Mathf.RoundToInt(c.r * 255f) << 16 | Mathf.RoundToInt(c.g * 255f) << 8 | Mathf.RoundToInt(c.b * 255f);
				weights.TryGetValue(key, out int n);
				weights[key] = n + 1;
			}
			if (weights.Count == 0)
				return new[] { Color.black };

			var colors = new List<Vector3>(weights.Count);   // Oklab
			var counts = new List<int>(weights.Count);
			foreach (var kv in weights)
			{
				colors.Add(Oklab(new Color((kv.Key >> 16 & 255) / 255f, (kv.Key >> 8 & 255) / 255f, (kv.Key & 255) / 255f)));
				counts.Add(kv.Value);
			}

			// Median cut: делим коробку с наибольшим «размах × вес» по самой длинной оси на взвешенной медиане.
			var boxes = new List<List<int>> { new List<int>(Enumerable(colors.Count)) };
			while (boxes.Count < count)
			{
				int bestBox = -1, bestAxis = 0;
				float bestScore = 0f;
				for (int b = 0; b < boxes.Count; b++)
				{
					if (boxes[b].Count < 2) continue;
					Vector3 min = Vector3.positiveInfinity, max = Vector3.negativeInfinity;
					int w = 0;
					foreach (int i in boxes[b]) { min = Vector3.Min(min, colors[i]); max = Vector3.Max(max, colors[i]); w += counts[i]; }
					Vector3 range = max - min;
					int axis = range.x >= range.y && range.x >= range.z ? 0 : range.y >= range.z ? 1 : 2;
					float score = range[axis] * Mathf.Sqrt(w);
					if (score > bestScore) { bestScore = score; bestBox = b; bestAxis = axis; }
				}
				if (bestBox < 0) break;

				List<int> box = boxes[bestBox];
				int ax = bestAxis;
				box.Sort((a, b) => colors[a][ax].CompareTo(colors[b][ax]));
				int total = 0;
				foreach (int i in box) total += counts[i];
				int acc = 0, split = 1;
				for (int k = 0; k < box.Count - 1; k++)
				{
					acc += counts[box[k]];
					if (acc * 2 >= total) { split = k + 1; break; }
					split = k + 1;
				}
				boxes[bestBox] = box.GetRange(0, split);
				boxes.Add(box.GetRange(split, box.Count - split));
			}

			var centers = new Vector3[boxes.Count];
			for (int b = 0; b < boxes.Count; b++)
				centers[b] = Mean(boxes[b], colors, counts);

			// k-means: несколько итераций.
			var assign = new int[colors.Count];
			for (int iter = 0; iter < 6; iter++)
			{
				for (int i = 0; i < colors.Count; i++)
				{
					float best = float.MaxValue;
					for (int c = 0; c < centers.Length; c++)
					{
						float d = (colors[i] - centers[c]).sqrMagnitude;
						if (d < best) { best = d; assign[i] = c; }
					}
				}
				var sum = new Vector3[centers.Length];
				var wsum = new int[centers.Length];
				for (int i = 0; i < colors.Count; i++) { sum[assign[i]] += colors[i] * counts[i]; wsum[assign[i]] += counts[i]; }
				for (int c = 0; c < centers.Length; c++)
					if (wsum[c] > 0) centers[c] = sum[c] / wsum[c];
			}

			var palette = new List<Color>();
			var seen = new HashSet<int>();
			foreach (Vector3 lab in centers)
			{
				Color c = To15Bit(FromOklab(lab));
				int key = Mathf.RoundToInt(c.r * 31f) << 10 | Mathf.RoundToInt(c.g * 31f) << 5 | Mathf.RoundToInt(c.b * 31f);
				if (seen.Add(key)) palette.Add(c);
			}
			palette.Sort((a, b) => (a.r * 0.299f + a.g * 0.587f + a.b * 0.114f).CompareTo(b.r * 0.299f + b.g * 0.587f + b.b * 0.114f));
			return palette.ToArray();
		}

		private static IEnumerable<int> Enumerable(int n) { for (int i = 0; i < n; i++) yield return i; }

		private static Vector3 Mean(List<int> box, List<Vector3> colors, List<int> counts)
		{
			Vector3 s = Vector3.zero;
			int w = 0;
			foreach (int i in box) { s += colors[i] * counts[i]; w += counts[i]; }
			return w > 0 ? s / w : Vector3.zero;
		}

		private static Color Nearest(Color[] palette, Color c)
		{
			Vector3 lab = Oklab(c);
			float best = float.MaxValue;
			Color result = palette[0];
			foreach (Color p in palette)
			{
				float d = (Oklab(p) - lab).sqrMagnitude;
				if (d < best) { best = d; result = p; }
			}
			result.a = 1f;
			return result;
		}

		public static Vector3 Oklab(Color c)
		{
			float r = ToLinear(c.r), g = ToLinear(c.g), b = ToLinear(c.b);
			float l = Cbrt(0.4122214708f * r + 0.5363325363f * g + 0.0514459929f * b);
			float m = Cbrt(0.2119034982f * r + 0.6806995451f * g + 0.1073969566f * b);
			float s = Cbrt(0.0883024619f * r + 0.2817188376f * g + 0.6299787005f * b);
			return new Vector3(
				0.2104542553f * l + 0.7936177850f * m - 0.0040720468f * s,
				1.9779984951f * l - 2.4285922050f * m + 0.4505937099f * s,
				0.0259040371f * l + 0.7827717662f * m - 0.8086757660f * s);
		}

		public static Color FromOklab(Vector3 lab)
		{
			float l = lab.x + 0.3963377774f * lab.y + 0.2158037573f * lab.z;
			float m = lab.x - 0.1055613458f * lab.y - 0.0638541728f * lab.z;
			float s = lab.x - 0.0894841775f * lab.y - 1.2914855480f * lab.z;
			l = l * l * l; m = m * m * m; s = s * s * s;
			float r = 4.0767416621f * l - 3.3077115913f * m + 0.2309699292f * s;
			float g = -1.2684380046f * l + 2.6097574011f * m - 0.3413193965f * s;
			float b = -0.0041960863f * l - 0.7034186147f * m + 1.7076147010f * s;
			return new Color(ToSrgb(r), ToSrgb(g), ToSrgb(b), 1f);
		}

		private static float ToLinear(float c) => c <= 0.04045f ? c / 12.92f : Mathf.Pow((c + 0.055f) / 1.055f, 2.4f);
		private static float ToSrgb(float c) { c = Mathf.Clamp01(c); return c <= 0.0031308f ? c * 12.92f : 1.055f * Mathf.Pow(c, 1f / 2.4f) - 0.055f; }
		private static float Cbrt(float v) => v < 0f ? -Mathf.Pow(-v, 1f / 3f) : Mathf.Pow(v, 1f / 3f);

		// ---------- Чтение исходников ----------

		private static readonly Dictionary<string, (long stamp, Color[] pixels, int w, int h)> Cache = new();

		/// <summary>Пиксели исходника: PNG/JPG читаются из файла как есть; остальные форматы (PSD, TGA…) — через импортированную текстуру.</summary>
		public static Color[] LoadPixels(Texture2D asset, out int width, out int height)
		{
			width = height = 0;
			string path = AssetDatabase.GetAssetPath(asset);
			if (string.IsNullOrEmpty(path) || !File.Exists(path))
				return null;

			long stamp = File.GetLastWriteTimeUtc(path).Ticks;
			if (Cache.TryGetValue(path, out var cached) && cached.stamp == stamp)
			{
				width = cached.w; height = cached.h;
				return cached.pixels;
			}

			Color[] pixels;
			string ext = Path.GetExtension(path).ToLowerInvariant();
			if (ext == ".png" || ext == ".jpg" || ext == ".jpeg")
			{
				var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false, false);
				try
				{
					if (!tex.LoadImage(File.ReadAllBytes(path)))
						return null;
					width = tex.width; height = tex.height;
					pixels = tex.GetPixels();
				}
				finally { UnityEngine.Object.DestroyImmediate(tex); }
			}
			else
			{
				// Через GPU: импортированная копия (ограничена maxTextureSize импортёра — поставь его побольше у исходника).
				width = asset.width; height = asset.height;
				var rt = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32,
					asset.isDataSRGB ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
				var previous = RenderTexture.active;
				Graphics.Blit(asset, rt);
				RenderTexture.active = rt;
				var tex = new Texture2D(width, height, TextureFormat.RGBA32, false, !asset.isDataSRGB);
				tex.ReadPixels(new Rect(0, 0, width, height), 0, 0);
				RenderTexture.active = previous;
				RenderTexture.ReleaseTemporary(rt);
				pixels = tex.GetPixels();
				UnityEngine.Object.DestroyImmediate(tex);
			}

			Cache[path] = (stamp, pixels, width, height);
			return pixels;
		}
	}
}
