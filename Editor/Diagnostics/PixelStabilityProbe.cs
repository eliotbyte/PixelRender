using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace EliotByte.PixelRender.Editor.Diagnostics
{
	/// <summary>
	/// Замер стабильности пиксельного рендера в ОТКРЫТОЙ сцене (любой, где есть PixelRenderManager). Сцена не меняется и
	/// не сохраняется: камера и настройки менеджера возвращаются на место.
	///
	/// Камера едет от своего текущего положения по сценарию (dolly / strafe / yaw / orbit / still). Каждый кадр рендерится
	/// трижды тем же запеканием: обычный цвет, номера клеток (отладка сборки 3: хеш «область + клетка», одинаковый у квадов
	/// и сборки) и источник пикселя (отладка 5: квад на ребре — пурпурный, сборка — зелёный/красный).
	///
	/// Главная метрика — <b>«клетка не замерзла»</b>: пиксель принадлежит той же клетке (тот же хеш — значит, её область
	/// не перепекалась), а цвет заметно сменился. При идеальном рендере клетка между перепеканиями не меняет цвет.
	/// Плюс: «мигание хозяина» (номер клетки A→B→A за 3 кадра — перепекание так не может, номера только растут),
	/// «мигание цвета» A→B→A, «разные цвета в клетке» (квад и сборка красят одну клетку по-разному).
	///
	/// Запуск: <c>unity command script eval</c> с кодом
	/// <c>EliotByte.PixelRender.Editor.Diagnostics.PixelStabilityProbe.Run("label path=dolly frames=90")</c>
	/// или меню Tools → Pixel Render → Diagnostics → Stability Probe. Отчёт — строка-результат и
	/// <c>PixelRenderProbe/&lt;label&gt;.txt</c> в корне проекта; карта <c>&lt;label&gt;_heat.png</c> (уменьшенная).
	///
	/// Параметры (через пробел, key=value): path=dolly|strafe|yaw|orbit|still, frames=90, speed=6 (м/с или °/с для yaw),
	/// w=1280 h=720, err= group= pad= bias= tile= (переопределить настройки менеджера), noedges, faces (оттенок на
	/// треугольник вместо текстур), crops (сохранить кадры худшего места: наш f-1, f и карта), warm=10 (кадров разгона).
	/// </summary>
	public static class PixelStabilityProbe
	{
		public const string OutputFolder = "PixelRenderProbe";

		[MenuItem("Tools/Pixel Render/Diagnostics/Stability Probe (dolly)")]
		private static void MenuDolly() => Debug.Log(Run("menu_dolly path=dolly"));

		[MenuItem("Tools/Pixel Render/Diagnostics/Stability Probe (orbit)")]
		private static void MenuOrbit() => Debug.Log(Run("menu_orbit path=orbit"));

		private sealed class Options
		{
			public string Label = "probe";
			public string Path = "dolly";
			public int Frames = 90, Warm = 10, Width = 1280, Height = 720;
			public float Speed = 6f, Ablate;
			public bool NoEdges, Faces, Crops, NoShadows, Strip, OwnerOff, Verbose;
			public readonly Dictionary<string, float> Overrides = new();

			public static Options Parse(string args)
			{
				var o = new Options();
				var parts = (args ?? "").Split(new[] { ' ' }, System.StringSplitOptions.RemoveEmptyEntries);

				foreach (var part in parts)
				{
					int eq = part.IndexOf('=');

					if (eq < 0)
					{
						switch (part)
						{
							case "noedges": o.NoEdges = true; break;
							case "faces": o.Faces = true; break;
							case "crops": o.Crops = true; break;
							case "noshadows": o.NoShadows = true; break;
							case "strip": o.Strip = true; break;
							case "owneroff": o.OwnerOff = true; break;
							case "verbose": o.Verbose = true; break;
							default: o.Label = part; break;
						}

						continue;
					}

					string key = part.Substring(0, eq), value = part.Substring(eq + 1);
					float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float number);

					switch (key)
					{
						case "path": o.Path = value; break;
						case "frames": o.Frames = Mathf.Max(3, (int)number); break;
						case "warm": o.Warm = Mathf.Max(0, (int)number); break;
						case "w": o.Width = (int)number; break;
						case "h": o.Height = (int)number; break;
						case "speed": o.Speed = number; break;
						case "ablate": o.Ablate = number; break;
						default: o.Overrides[key] = number; break;
					}
				}

				return o;
			}
		}

		// Кадр: цвет, номер клетки, источник.
		private sealed class Frame
		{
			public Color32[] Color, Cell, Kind;
			public int Bakes;
		}

		private const byte KindNone = 0, KindQuad = 1, KindResolve = 2;

		/// <summary>Несколько замеров через «;» — подряд в одном вызове: редактор между ними не тикает (трафик, время суток
		/// и т. п. не сдвигаются), поэтому варианты A/B сравнимы. Общие параметры — после «|»: "a owneroff; b | path=dolly faces".</summary>
		public static string Run(string args)
		{
			string common = "";
			int bar = args.IndexOf('|');
			if (bar >= 0) { common = args.Substring(bar + 1); args = args.Substring(0, bar); }
			var sb = new StringBuilder();
			foreach (var one in args.Split(';'))
				if (one.Trim().Length > 0)
					sb.AppendLine(RunOne(common + " " + one));
			return sb.ToString();
		}

		private static string RunOne(string args)
		{
			var o = Options.Parse(args);
			var manager = Object.FindFirstObjectByType<PixelRenderManager>();

			if (manager == null)
				return "PixelStabilityProbe: в открытой сцене нет PixelRenderManager.";

			var camera = manager.GetComponent<Camera>();
			var report = new StringBuilder();
			report.AppendLine($"probe {o.Label}  scene {UnityEngine.SceneManagement.SceneManager.GetActiveScene().name}  path {o.Path} speed {o.Speed} frames {o.Frames}  {o.Width}x{o.Height}");

			// Ошибки компиляции шейдеров конвейера — сразу в отчёт (иначе замер молча идёт на старом варианте).
			foreach (string shaderName in new[] { "EliotByte/PixelRender/Source", "EliotByte/PixelRender/Resolve", "EliotByte/PixelRender/Edges" })
			{
				var shader = Shader.Find(shaderName);
				if (shader == null) { report.AppendLine($"  !! {shaderName}: не найден"); continue; }
				foreach (var message in ShaderUtil.GetShaderMessages(shader))
					if (message.severity == UnityEditor.Rendering.ShaderCompilerMessageSeverity.Error)
						report.AppendLine($"  !! {shaderName}: line {message.line}: {message.message}");
			}

			foreach (string guid in AssetDatabase.FindAssets("t:ComputeShader PixelRender"))
			{
				var compute = AssetDatabase.LoadAssetAtPath<ComputeShader>(AssetDatabase.GUIDToAssetPath(guid));
				if (compute == null) continue;
				foreach (var message in ShaderUtil.GetComputeShaderMessages(compute))
					if (message.severity == UnityEditor.Rendering.ShaderCompilerMessageSeverity.Error)
						report.AppendLine($"  !! {compute.name}: line {message.line}: {message.message}");
			}

			// Отключаем скрипты камеры (орбиты и т. п.), чтобы они не двигали её.
			var behaviours = new List<Behaviour>();

			foreach (var b in camera.GetComponents<MonoBehaviour>())
				if (b != manager && b.enabled) { behaviours.Add(b); b.enabled = false; }

			var savedPosition = camera.transform.position;
			var savedRotation = camera.transform.rotation;
			var savedTarget = camera.targetTexture;
			var saved = Snapshot(manager);
			var screen = new RenderTexture(o.Width, o.Height, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.HideAndDontSave };
			var readback = new Texture2D(o.Width, o.Height, TextureFormat.RGBA32, false);
			camera.targetTexture = screen;
			var shadowLights = new List<(Light, LightShadows)>();

			if (o.NoShadows)
				foreach (var light in Object.FindObjectsByType<Light>(FindObjectsSortMode.None))
					if (light.shadows != LightShadows.None) { shadowLights.Add((light, light.shadows)); light.shadows = LightShadows.None; }

			try
			{
				Apply(manager, o, report);
				Shader.SetGlobalFloat("_PixelRenderDebugFaces", o.Faces ? 1f : 0f);
				Shader.SetGlobalFloat("_PixelRenderEdgeAblate", o.Ablate);
				Shader.SetGlobalFloat("_PixelRenderOwnerOff", o.OwnerOff ? 1f : 0f);
				if (o.Ablate != 0f) report.AppendLine($"  ablate {o.Ablate} (1 — глубина центра, 2 — уровень, 4 — отсечение в пикселе, 8 — предел углов)");
				Measure(o, manager, camera, screen, readback, report);
			}
			catch (System.Exception e)
			{
				report.AppendLine("EXCEPTION " + e);
			}
			finally
			{
				Shader.SetGlobalFloat("_PixelRenderDebugFaces", 0f);
				Shader.SetGlobalFloat("_PixelRenderEdgeAblate", 0f);
				Shader.SetGlobalFloat("_PixelRenderOwnerOff", 0f);
				Restore(manager, saved);
				foreach (var (light, shadows) in shadowLights) light.shadows = shadows;
				manager.DebugResolveMode = 0;
				manager.DebugHideResolve = false;
				camera.transform.SetPositionAndRotation(savedPosition, savedRotation);
				camera.targetTexture = savedTarget;
				foreach (var b in behaviours) b.enabled = true;
				Object.DestroyImmediate(screen);
				Object.DestroyImmediate(readback);
				ResetBake(manager);
				manager.Step();
			}

			Directory.CreateDirectory(OutputFolder);
			File.WriteAllText(Path.Combine(OutputFolder, o.Label + ".txt"), report.ToString());
			return report.ToString();
		}

		// ------------------------------------------------------------------ настройки

		private static Dictionary<string, object> Snapshot(PixelRenderManager m) => new()
		{
			["err"] = m.BakeMaxError, ["group"] = m.BakeGroup, ["pad"] = m.EdgePadding, ["bias"] = m.EdgeBias,
			["tile"] = m.TileSize, ["tol"] = m.DepthTolerance, ["edges"] = m.EdgeQuads
		};

		private static readonly Dictionary<FieldInfo, object> _restoreFields = new();

		private static void Restore(PixelRenderManager m, Dictionary<string, object> s)
		{
			foreach (var kv in _restoreFields) kv.Key.SetValue(m, kv.Value);
			_restoreFields.Clear();
			m.BakeMaxError = (float)s["err"]; m.BakeGroup = (float)s["group"]; m.EdgePadding = (float)s["pad"];
			m.EdgeBias = (float)s["bias"]; m.TileSize = (float)s["tile"]; m.DepthTolerance = (float)s["tol"];
			m.EdgeQuads = (bool)s["edges"];
		}

		private static void Apply(PixelRenderManager m, Options o, StringBuilder report)
		{
			foreach (var kv in o.Overrides)
			{
				switch (kv.Key)
				{
					case "err": m.BakeMaxError = kv.Value; break;
					case "group": m.BakeGroup = kv.Value; break;
					case "pad": m.EdgePadding = kv.Value; break;
					case "bias": m.EdgeBias = kv.Value; break;
					case "tile": m.TileSize = kv.Value; break;
					case "tol": m.DepthTolerance = kv.Value; break;
					default:
						// Любое публичное float/int/bool поле менеджера по имени.
						var field = typeof(PixelRenderManager).GetField(kv.Key, BindingFlags.Public | BindingFlags.Instance);
						if (field == null) { report.AppendLine($"  ? неизвестный параметр {kv.Key}"); break; }
						if (!_restoreFields.ContainsKey(field)) _restoreFields[field] = field.GetValue(m);
						report.AppendLine($"  {kv.Key} = {kv.Value}");
						if (field.FieldType == typeof(float)) field.SetValue(m, kv.Value);
						else if (field.FieldType == typeof(int)) field.SetValue(m, (int)kv.Value);
						else if (field.FieldType == typeof(bool)) field.SetValue(m, kv.Value > 0.5f);
						break;
				}
			}

			if (o.NoEdges) m.EdgeQuads = false;
			report.AppendLine($"  cell {m.CellSize(o.Height)} px  err {m.BakeMaxError}  group {m.BakeGroup}  tile {m.TileSize}  edges {m.EdgeQuads} pad {m.EdgePadding} bias {m.EdgeBias}  faces {o.Faces}  noshadows {o.NoShadows}  owneroff {o.OwnerOff}");
		}

		// ------------------------------------------------------------------ камера

		private static void Pose(Options o, Camera camera, Vector3 p0, Quaternion r0, int f)
		{
			float t = f / 60f;
			Vector3 forward = r0 * Vector3.forward, right = r0 * Vector3.right;
			Vector3 flatForward = Vector3.ProjectOnPlane(forward, Vector3.up).normalized;
			if (flatForward.sqrMagnitude < 1e-4f) flatForward = Vector3.forward;

			switch (o.Path)
			{
				case "still":
					camera.transform.SetPositionAndRotation(p0, r0);
					break;
				case "strafe":
					camera.transform.SetPositionAndRotation(p0 + right * (o.Speed * t), r0);
					break;
				case "yaw":
					camera.transform.SetPositionAndRotation(p0, Quaternion.AngleAxis(o.Speed * t, Vector3.up) * r0);
					break;
				case "orbit":
				{
					// Облёт точки в 20 м впереди камеры (или где луч камеры встречает землю), o.Speed — °/с.
					Vector3 pivot = p0 + forward * 20f;
					if (Physics.Raycast(p0, forward, out var hit, 500f)) pivot = hit.point;
					var spin = Quaternion.AngleAxis(o.Speed * t, Vector3.up);
					Vector3 p = pivot + spin * (p0 - pivot);
					camera.transform.SetPositionAndRotation(p, Quaternion.LookRotation(pivot - p, Vector3.up));
					break;
				}
				default: // dolly: вперёд по горизонтали с лёгким покачиванием (как машина)
				{
					float sway = Mathf.Sin(t * 2.2f) * 0.6f;
					Vector3 p = p0 + flatForward * (o.Speed * t) + right * sway;
					var r = Quaternion.AngleAxis(Mathf.Sin(t * 1.3f) * 1.5f, Vector3.up) * r0;
					camera.transform.SetPositionAndRotation(p, r);
					break;
				}
			}
		}

		// ------------------------------------------------------------------ замер

		private static void Measure(Options o, PixelRenderManager manager, Camera camera, RenderTexture screen, Texture2D readback, StringBuilder report)
		{
			int w = o.Width, h = o.Height, n = w * h;
			Vector3 p0 = camera.transform.position;
			Quaternion r0 = camera.transform.rotation;
			ResetBake(manager);

			var history = new Frame[3];
			var heatFreeze = new int[n];
			var heatOwner = new int[n];
			long ours = 0, quadPixels = 0, frozenChecks = 0;
			long newCells = 0, newChanged = 0;
			var popByFrame = new List<int>();
			long freezeQQ = 0, freezeRR = 0, freezeMixed = 0;
			long freezeBorder = 0, flickerSame = 0, flickerOwner = 0, flickerNew = 0, flickerOther = 0, flickerBorder = 0;
			long freezeQuad = 0, freezeResolve = 0, ownerFlicker = 0, colorFlickerQuad = 0, colorFlickerResolve = 0;
			long splitCells = 0, cellsTotal = 0, splitQuadResolve = 0;
			long sliverPixels = 0;
			long bigPixels = 0; int bigPeak = 0, bigFrames = 0, bigFirst = -1;
			float bigCell = manager.CellSize(h);
			int measured = 0, bakesTotal = 0;
			int worstFrame = -1, worstCount = -1;
			Color32[] worstPrev = null, worstCur = null;
			int[] worstMap = null;
			var freezeByFrame = new List<int>();
			int stripBest = -1, stripX = 0, stripY = 0, stripFrame = -1;
			Frame[] stripFrames = null;
			bool[] stripMask = null;

			int total = o.Warm + o.Frames;

			for (int f = 0; f < total; f++)
			{
				Pose(o, camera, p0, r0, f);
				int bakesBefore = manager.BakeCount;

				manager.DebugResolveMode = 0;
				var frame = new Frame { Color = Render(manager, camera, screen, readback) };
				frame.Bakes = manager.BakeCount - bakesBefore;
				manager.DebugResolveMode = 3;
				frame.Cell = Render(manager, camera, screen, readback);
				manager.DebugResolveMode = 5;
				frame.Kind = Render(manager, camera, screen, readback);
				manager.DebugResolveMode = 0;

				history[0] = history[1];
				history[1] = history[2];
				history[2] = frame;

				if (f < o.Warm || history[1] == null)
					continue;

				measured++;
				bakesTotal += frame.Bakes;
				var prev = history[1];
				var prev2 = history[0];
				int frameFreeze = 0;
				var flickerMask = o.Strip ? new bool[n] : null;
				int[] frameMap = o.Crops ? new int[n] : null;

				// Клетки прошлого кадра — пиксели, чья клетка в нём не встречалась («новая сетка»: перепекание или
				// сетка, которая не держится между кадрами), и сменили цвет.
				var prevIds = new HashSet<uint>();
				for (int i = 0; i < n; i++) if (KindOf(prev.Kind[i]) != KindNone) prevIds.Add(Id(prev.Cell[i]));
				int frameNew = 0, frameNewChanged = 0;

				// Цвета клеток в этом кадре (разные цвета внутри одной клетки).
				var cellColors = new Dictionary<uint, CellStat>();

				for (int i = 0; i < n; i++)
				{
					byte kind = KindOf(frame.Kind[i]);

					if (kind == KindNone)
						continue;

					ours++;
					if (kind == KindQuad) quadPixels++;
					uint id = Id(frame.Cell[i]);

					if (!cellColors.TryGetValue(id, out var stat))
						stat = new CellStat { First = frame.Color[i] };

					stat.Pixels++;
					if (!prevIds.Contains(id)) { frameNew++; if (!Same(prev.Color[i], frame.Color[i])) frameNewChanged++; }
					if (kind == KindQuad) stat.Quad++; else stat.Resolve++;
					if (!Same(stat.First, frame.Color[i])) stat.Mixed = true;
					cellColors[id] = stat;

					// Клетка не замерзла: та же клетка в прошлом кадре, цвет другой.
					if (KindOf(prev.Kind[i]) != KindNone && Id(prev.Cell[i]) == id)
					{
						frozenChecks++;

						if (!Same(prev.Color[i], frame.Color[i]))
						{
							frameFreeze++;
							heatFreeze[i]++;
							if (frameMap != null) frameMap[i] = 1;
							if (flickerMask != null) flickerMask[i] = true;
							if (kind == KindQuad) freezeQuad++; else freezeResolve++;
							if (Border(frame, i, w, h)) freezeBorder++;
							byte pk = KindOf(prev.Kind[i]);
							if (pk == KindQuad && kind == KindQuad) freezeQQ++;
							else if (pk == KindResolve && kind == KindResolve) freezeRR++;
							else freezeMixed++;
						}
					}

					if (prev2 != null)
					{
						// Мигание хозяина A→B→A.
						uint a = Id(prev2.Cell[i]), b = Id(prev.Cell[i]);
						if (a == id && b != id && KindOf(prev2.Kind[i]) != KindNone)
						{
							ownerFlicker++;
							heatOwner[i]++;
							if (frameMap != null) frameMap[i] |= 2;
							if (flickerMask != null) flickerMask[i] = true;
						}

						// Мигание цвета A→B→A.
						if (Same(prev2.Color[i], frame.Color[i]) && !Same(prev.Color[i], frame.Color[i]))
						{
							if (kind == KindQuad) colorFlickerQuad++; else colorFlickerResolve++;
							if (a == id && b == id) flickerSame++;          // клетка та же — перекраска
							else if (a == id) flickerOwner++;               // хозяин A→B→A
							else if (a != b && b != id) flickerNew++;      // три разные клетки — сетка сменилась (перепекание)
							else flickerOther++;
							if (Border(frame, i, w, h)) flickerBorder++;
						}
					}
				}

				int frameBig = 0;

				foreach (var kv in cellColors)
				{
					cellsTotal++;
					if (kv.Value.Mixed) { splitCells++; if (kv.Value.Quad > 0 && kv.Value.Resolve > 0) splitQuadResolve++; }
					// Крупная клетка: свежая сетка даёт клетки ≈ cell×cell; клетка в 4+ раза больше — тайл со старой
					// сеткой, запечённой с другого ракурса (например, выехал из-за края экрана, а ошибку его не считали).
					if (kv.Value.Pixels > 4f * bigCell * bigCell) frameBig += kv.Value.Pixels;
				}

				bigPixels += frameBig;
				bigPeak = Mathf.Max(bigPeak, frameBig);
				if (frameBig > 0.002f * n) { bigFrames++; if (bigFirst < 0) bigFirst = f; }

				// «Обрезки»: пиксель, у которого по горизонтали или вертикали своя клетка шириной 1–2 px
				// (клетка должна быть целой — cell×cell).
				sliverPixels += CountSlivers(frame, w, h, manager.CellSize(h));

				freezeByFrame.Add(frameFreeze);
				newCells += frameNew; newChanged += frameNewChanged;
				popByFrame.Add(frameNewChanged);
				if (o.Verbose) report.AppendLine($"    f{f}: bakes {frame.Bakes}  новые клетки {frameNew} (сменили цвет {frameNewChanged})  не замерзла {frameFreeze}");

				if (flickerMask != null)
				{
					// Блок 64×64 с наибольшим числом мигающих пикселей — лента из трёх кадров (цвет / клетки / источник), ×4.
					int best = -1, bx = 0, by = 0;
					for (int y0 = 0; y0 + 64 <= h; y0 += 32)
					for (int x0 = 0; x0 + 64 <= w; x0 += 32)
					{
						int c = 0;
						for (int y = y0; y < y0 + 64; y++) for (int x = x0; x < x0 + 64; x++) if (flickerMask[y * w + x]) c++;
						if (c > best) { best = c; bx = x0; by = y0; }
					}
					if (best > stripBest) { stripBest = best; stripFrames = new[] { prev2, prev, frame }; stripX = bx; stripY = by; stripMask = flickerMask; stripFrame = f; }
				}

				if (frameFreeze > worstCount)
				{
					worstCount = frameFreeze;
					worstFrame = f;
					if (o.Crops) { worstPrev = prev.Color; worstCur = frame.Color; worstMap = frameMap; }
				}
			}

			double perFrame(long v) => measured > 0 ? v / (double)measured : 0;
			double pct(long v, long of) => of > 0 ? 100.0 * v / of : 0;
			long freeze = freezeQuad + freezeResolve;

			report.AppendLine($"  кадров {measured}, перепеканий {bakesTotal} ({perFrame(bakesTotal):0.00}/кадр), наших пикселей {perFrame(ours):0}/кадр, из них квады {pct(quadPixels, ours):0.0}%");
			report.AppendLine($"  НЕ ЗАМЕРЗЛА (та же клетка, другой цвет): {perFrame(freeze):0.0} пикс/кадр = {pct(freeze, frozenChecks):0.000}% проверок   [квады {perFrame(freezeQuad):0.0} | сборка {perFrame(freezeResolve):0.0}]");
			report.AppendLine($"      источник в f-1 → f: квад→квад {perFrame(freezeQQ):0} | сборка→сборка {perFrame(freezeRR):0} | квад↔сборка {perFrame(freezeMixed):0}");
			report.AppendLine($"      из них на границе клетки (сосед по 4 направлениям — другая клетка): {pct(freezeBorder, freeze):0}%");
			report.AppendLine($"  НОВЫЕ КЛЕТКИ (номера нет в прошлом кадре): {perFrame(newCells):0} пикс/кадр, из них сменили цвет {perFrame(newChanged):0}");
			report.AppendLine($"      хлопки по кадрам: пик {Percentile(popByFrame, 1f)}, 99% {Percentile(popByFrame, 0.99f)}, 95% {Percentile(popByFrame, 0.95f)}, кадров с хлопком > 5% экрана {popByFrame.FindAll(v => v > w * h / 20).Count}");
			report.AppendLine($"  мигание хозяина A→B→A:  {perFrame(ownerFlicker):0.0} пикс/кадр");
			// Цвет A→B→A в пикселе, где клетки разные, — обычно просто движение (клетки проезжают через пиксель); считаем
			// только когда в f-2 и f клетка одна и та же.
			report.AppendLine($"  мигание цвета A→B→A при той же клетке в f-2 и f: {perFrame(flickerSame + flickerOwner):0.0} пикс/кадр  [клетка та же и в f-1: {perFrame(flickerSame):0} | хозяин сменился на кадр: {perFrame(flickerOwner):0}]");
			report.AppendLine($"  клеток с разными цветами: {pct(splitCells, cellsTotal):0.00}% ({perFrame(splitCells):0.0}/кадр, из них квад+сборка {perFrame(splitQuadResolve):0.0})");
			report.AppendLine($"  обрезки (полоски 1–2 px):  {perFrame(sliverPixels):0.0} пикс/кадр");
			report.AppendLine($"  КРУПНЫЕ КЛЕТКИ (> 4 нормальных, старая сетка): {perFrame(bigPixels):0} пикс/кадр, пик {bigPeak}, кадров > 0.2% экрана {bigFrames} (первый {bigFirst})");
			report.AppendLine($"  худший кадр {worstFrame} ({worstCount} пикс), медиана {Median(freezeByFrame)}");
			report.AppendLine("  горячие места (сетка 8×4, «не замерзла» + «мигание хозяина», % от суммы): " + HotSpots(heatFreeze, heatOwner, w, h));

			Directory.CreateDirectory(OutputFolder);
			SaveHeat(Path.Combine(OutputFolder, o.Label + "_heat.png"), heatFreeze, heatOwner, history[2]?.Color, w, h);
			report.AppendLine($"  карта: {OutputFolder}/{o.Label}_heat.png (красный — не замерзла, жёлтый — мигание хозяина, ½ размера)");

			if (stripFrames != null)
			{
				SaveStrip(Path.Combine(OutputFolder, o.Label + "_strip.png"), stripFrames, stripMask, stripX, stripY, w);
				report.AppendLine($"  лента: {o.Label}_strip.png — кадры {stripFrame - 2}..{stripFrame}, блок x {stripX} y {h - stripY - 64} (сверху), дефектов {stripBest}; ряды: цвет, клетки, источник (пурпур — квад), метки мигания");
			}

			if (o.Crops && worstCur != null)
			{
				SavePng(Path.Combine(OutputFolder, o.Label + "_worst_prev.png"), worstPrev, w, h);
				SavePng(Path.Combine(OutputFolder, o.Label + "_worst_cur.png"), worstCur, w, h);
				var marks = new Color32[w * h];
				for (int i = 0; i < marks.Length; i++)
					marks[i] = worstMap[i] == 0 ? Dim(worstCur[i]) : worstMap[i] == 1 ? new Color32(255, 0, 0, 255) : new Color32(255, 255, 0, 255);
				SavePng(Path.Combine(OutputFolder, o.Label + "_worst_marks.png"), marks, w, h);
				report.AppendLine($"  худший кадр: {o.Label}_worst_prev/cur/marks.png");
			}
		}

		private struct CellStat
		{
			public Color32 First;
			public int Pixels, Quad, Resolve;
			public bool Mixed;
		}

		private static bool Border(Frame frame, int i, int w, int h)
		{
			uint id = Id(frame.Cell[i]);
			int x = i % w, y = i / w;
			return (x > 0 && Id(frame.Cell[i - 1]) != id) || (x < w - 1 && Id(frame.Cell[i + 1]) != id)
				|| (y > 0 && Id(frame.Cell[i - w]) != id) || (y < h - 1 && Id(frame.Cell[i + w]) != id);
		}

		private static int CountSlivers(Frame frame, int w, int h, float cell)
		{
			int count = 0;
			int c = Mathf.RoundToInt(cell);
			if (c < 4) return 0;

			for (int y = 0; y < h; y++)
			{
				int x = 0;

				while (x < w)
				{
					uint id = Id(frame.Cell[y * w + x]);
					bool ourRun = KindOf(frame.Kind[y * w + x]) != KindNone;
					int start = x;
					while (x < w && Id(frame.Cell[y * w + x]) == id) x++;
					int run = x - start;
					// Полоска в 1–2 px между двумя другими клетками (не у края экрана).
					if (ourRun && run <= 2 && start > 0 && x < w)
						count += run;
				}
			}

			return count;
		}

		private static string HotSpots(int[] a, int[] b, int w, int h)
		{
			const int gx = 8, gy = 4;
			var sums = new long[gx * gy];
			long total = 0;

			for (int y = 0; y < h; y++)
			for (int x = 0; x < w; x++)
			{
				int v = a[y * w + x] + b[y * w + x];
				if (v == 0) continue;
				// y = 0 внизу (ReadPixels) — переворачиваем, чтобы ряд 0 был верхним.
				sums[(gy - 1 - y * gy / h) * gx + x * gx / w] += v;
				total += v;
			}

			if (total == 0) return "нет";
			var order = new List<int>();
			for (int i = 0; i < sums.Length; i++) order.Add(i);
			order.Sort((i, j) => sums[j].CompareTo(sums[i]));
			var sb = new StringBuilder();

			for (int k = 0; k < 4 && sums[order[k]] > 0; k++)
				sb.Append($"[ряд {order[k] / gx}, кол {order[k] % gx}] {100.0 * sums[order[k]] / total:0}%  ");

			return sb.ToString();
		}

		private static int Percentile(List<int> values, float q)
		{
			if (values.Count == 0) return 0;
			var copy = new List<int>(values);
			copy.Sort();
			return copy[Mathf.Clamp(Mathf.CeilToInt(q * copy.Count) - 1, 0, copy.Count - 1)];
		}

		private static string Median(List<int> values)
		{
			if (values.Count == 0) return "-";
			var copy = new List<int>(values);
			copy.Sort();
			return copy[copy.Count / 2].ToString();
		}

		// ------------------------------------------------------------------ общее

		private static byte KindOf(Color32 c)
		{
			// Отладка 5: квад — (1, 0, 1); сборка — зелёный (0,1,0) или красный «зубец» (1,0,0). Остальное — не наше.
			if (c.r > 200 && c.g < 50 && c.b > 200) return KindQuad;
			if ((c.r < 50 && c.g > 200 && c.b < 50) || (c.r > 200 && c.g < 50 && c.b < 50)) return KindResolve;
			return KindNone;
		}

		private static uint Id(Color32 c) => (uint)(c.r << 16 | c.g << 8 | c.b);

		private static bool Same(Color32 a, Color32 b) =>
			Mathf.Abs(a.r - b.r) + Mathf.Abs(a.g - b.g) + Mathf.Abs(a.b - b.b) <= 9;

		private static Color32 Dim(Color32 c) => new((byte)(c.r / 3), (byte)(c.g / 3), (byte)(c.b / 3), 255);

		private static void ResetBake(PixelRenderManager manager) =>
			typeof(PixelRenderManager).GetField("_surfaceBaked", BindingFlags.NonPublic | BindingFlags.Instance)?.SetValue(manager, false);

		private static Color32[] Render(PixelRenderManager manager, Camera camera, RenderTexture screen, Texture2D readback)
		{
			manager.Step();
			manager.RenderSourceNow();
			RenderPipeline.SubmitRenderRequest(camera, new RenderPipeline.StandardRequest { destination = screen });
			var previous = RenderTexture.active;
			RenderTexture.active = screen;
			readback.ReadPixels(new Rect(0, 0, screen.width, screen.height), 0, 0);
			readback.Apply();
			RenderTexture.active = previous;
			return readback.GetPixels32();
		}

		private static void SaveStrip(string path, Frame[] frames, bool[] mask, int x0, int y0, int w)
		{
			const int B = 64, S = 4;
			int sw = 3 * B * S + 2 * 4, sh = 4 * B * S + 3 * 4;
			var pixels = new Color32[sw * sh];
			for (int i = 0; i < pixels.Length; i++) pixels[i] = new Color32(40, 40, 40, 255);

			for (int col = 0; col < 3; col++)
			for (int row = 0; row < 4; row++)
			for (int y = 0; y < B; y++)
			for (int x = 0; x < B; x++)
			{
				int i = (y0 + y) * w + x0 + x;
				var fr = frames[col];
				Color32 c = row switch
				{
					0 => fr.Color[i],
					1 => fr.Cell[i],
					2 => fr.Kind[i],
					_ => col == 2 && mask[i] ? new Color32(255, 0, 0, 255) : Dim(fr.Color[i]),   // красный — «не замерзла» или «хозяин A→B→A» в последнем кадре
				};
				// Ряд 0 — сверху картинки (y в PNG снизу вверх).
				int oy = (3 - row) * (B * S + 4);
				int ox = col * (B * S + 4);
				for (int dy = 0; dy < S; dy++)
				for (int dx = 0; dx < S; dx++)
					pixels[(oy + y * S + dy) * sw + ox + x * S + dx] = c;
			}

			SavePng(path, pixels, sw, sh);
		}

		private static void SaveHeat(string path, int[] freeze, int[] owner, Color32[] last, int w, int h)
		{
			int sw = w / 2, sh = h / 2;
			var pixels = new Color32[sw * sh];

			for (int y = 0; y < sh; y++)
			for (int x = 0; x < sw; x++)
			{
				int f = 0, o = 0;
				for (int dy = 0; dy < 2; dy++)
				for (int dx = 0; dx < 2; dx++)
				{
					int i = (y * 2 + dy) * w + x * 2 + dx;
					f += freeze[i]; o += owner[i];
				}

				Color32 bg = last != null ? Dim(last[y * 2 * w + x * 2]) : new Color32(0, 0, 0, 255);
				if (f == 0 && o == 0) { pixels[y * sw + x] = bg; continue; }
				byte fr = (byte)Mathf.Min(255, 80 + f * 20), og = (byte)Mathf.Min(255, 80 + o * 20);
				pixels[y * sw + x] = f >= o ? new Color32(fr, 0, 0, 255) : new Color32(og, og, 0, 255);
			}

			SavePng(path, pixels, sw, sh);
		}

		private static void SavePng(string path, Color32[] pixels, int w, int h)
		{
			var texture = new Texture2D(w, h, TextureFormat.RGBA32, false);
			texture.SetPixels32(pixels);
			texture.Apply();
			File.WriteAllBytes(path, texture.EncodeToPNG());
			Object.DestroyImmediate(texture);
		}
	}
}
