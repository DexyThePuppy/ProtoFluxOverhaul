using System.Reflection;
using System.Reflection.Emit;

using FrooxEngine.ProtoFlux.Runtimes.Execution.Nodes;
using FrooxEngine.UIX;

namespace ProtoFluxOverhaul;

// Each local timeline has one moving native UIX chunk. Its children are ordinary, independently
// pickable Images. Their relative positions change only when UIX resizes or we rebase the clock.
[HarmonyPatch]
internal static class DisplayTicks {
	private const float Duration = ImpulseDisplay.DURATION;
	private static readonly ConditionalWeakTable<Slot, Timeline> Active = new();
	private static readonly ConditionalWeakTable<World, Animation> Animations = new();
	// Children of a fully local node are ordinary children in Slot.Duplicate's traversal.
	internal static bool OwnsRoot(Slot slot) => slot.IsLocalElement &&
		slot.Parent is { } parent && Active.TryGetValue(parent, out var track) && track.Root == slot;
	private static int failed;
	private static readonly Func<RectTransform, GraphicsChunk> GetChunk = Bind<Func<RectTransform, GraphicsChunk>>(
		typeof(RectTransform).GetProperty("GraphicsChunk", BindingFlags.NonPublic | BindingFlags.Instance)?.GetGetMethod(true));
	private static readonly Action<GraphicsChunk, float2> SetPickOffset = Bind<Action<GraphicsChunk, float2>>(
		typeof(GraphicsChunk).GetProperty(nameof(GraphicsChunk.ComittedOffset))?.GetSetMethod(true));

	private static T Bind<T>(MethodInfo method) where T : Delegate {
		try { return method?.CreateDelegate<T>(); } catch (ArgumentException) { return null; } catch (MemberAccessException) { return null; }
	}

	private static bool Prepare() => GetChunk != null && SetPickOffset != null && TargetMethod() != null;
	private static MethodBase TargetMethod() => AccessTools.DeclaredMethod(typeof(ImpulseDisplay), "Display");

	private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator) {
		var code = new List<CodeInstruction>(instructions);
		var add = SymbolExtensions.GetMethodInfo<Slot>(s => s.AddSlot("Indicator", false));
		var tween = SymbolExtensions.GetMethodInfo<IField<float2>>(f => f.TweenFromTo(float2.Zero, float2.One, Duration, CurvePreset.Linear, null, null));
		int marker = code.FindIndex(i => i.opcode == OpCodes.Ldstr && Equals(i.operand, "Indicator"));
		if (marker < 0 || marker + 2 >= code.Count || code[marker + 1].opcode != OpCodes.Ldc_I4_0 || !code[marker + 2].Calls(add)) return code;
		int exit = code.FindIndex(marker, i => i.opcode == OpCodes.Leave || i.opcode == OpCodes.Leave_S);
		if (exit < 0 || code.GetRange(marker, exit - marker).FindAll(i => i.Calls(tween)).Count != 2) return code;
		var native = generator.DefineLabel();
		var done = generator.DefineLabel();
		code[marker].labels.Add(native);
		code[exit].labels.Add(done);
		CodeInstruction[] draw = [
			new(OpCodes.Dup), new(OpCodes.Ldarg_1),
			new(OpCodes.Call, AccessTools.DeclaredMethod(typeof(DisplayTicks), nameof(TryDraw))),
			new(OpCodes.Brfalse, native), new(OpCodes.Pop), new(OpCodes.Br, done)
		];
		code.InsertRange(marker, draw);
		return code;
	}

	private static bool TryDraw(Slot timeline, FrooxEngineContext context) {
		if (timeline == null || timeline.World.IsDestroyed || timeline.World.IsDisposed) return false;
		Active.TryGetValue(timeline, out var track);
		try {
			if (Volatile.Read(ref failed) != 0 || !WirePulseTrace.Enabled || timeline.World.Session != null ||
				!PulseOwnership.Styled(timeline.GetComponentInParents<ProtoFluxNodeVisual>()) ||
				timeline.GetComponent<RectTransform>() is not { } parent || !CanGroup(parent, track?.Root)) {
				track?.Close(resumeNative: true);
				return false;
			}
			var now = timeline.World.Time.WorldTime;
			var tint = (colorX)ColorHSV.Hue(MathX.Frac(context.LocalUser.AllocationID * 0.1f)).SetA(0.25f);
			if (track == null) {
				track = new Timeline(parent, now);
				Active.Add(timeline, track);
				Animations.GetValue(timeline.World, static w => new Animation(w)).Register(track);
			}
			track.Add(now, tint);
			return true;
		} catch (Exception e) {
			ReportFailure(e);
			track?.Close(resumeNative: true);
			return false;
		}
	}

	private static void ReportFailure(Exception error) {
		Logger.ErrorOnce(ref failed, "Using native ImpulseDisplay timeline ticks after a UIX error.", error);
	}

	private sealed class Animation(World world) {
		private readonly RawList<Timeline> timelines = new();
		private bool disposed;

		internal void Register(Timeline track) {
			timelines.Add(track);
			if (timelines.Count != 1) return;
			try {
				world.WorldDestroyed += WorldDestroyed;
				world.Coroutines.StartCoroutine(Run());
			} catch {
				Dispose();
				throw;
			}
		}

		private IEnumerator<Context> Run() {
			try {
				while (timelines.Count != 0) {
					yield return Context.WaitForNextUpdate();
					if (disposed || world.IsDisposed || world.IsDestroyed) yield break;
					double now = world.Time.WorldTime;
					bool native = world.Session != null || !WirePulseTrace.Enabled || Volatile.Read(ref failed) != 0;
					// Callbacks may append tracks, or close any track. Only this loop removes
					// list entries; a track appended during this update starts on the next one.
					for (int i = timelines.Count - 1; i >= 0; i--) {
						var track = timelines[i];
						try { track.Update(now, native); } catch (Exception e) {
							ReportFailure(e);
							track.Close(resumeNative: true);
						}
						if (track.Closed) timelines.FastRemoveAt(i);
					}
				}
			} finally { Dispose(); }
		}

		private void WorldDestroyed(World _) => world.RunSynchronously(Dispose, evenIfDisposed: true);

		private void Dispose() {
			if (disposed) return;
			disposed = true;
			Animations.Remove(world);
			world.WorldDestroyed -= WorldDestroyed;
			foreach (var track in timelines) track.Close();
			timelines.Clear();
		}
	}

	private static bool CanGroup(RectTransform parent, Slot root) {
		var slot = parent.Slot;
		int ownChild = root == null ? 0 : 1;
		if (parent.Canvas == null || !slot.IsActive || !(parent.LocalCommitedRect.width > 0) ||
			slot.ChildrenCount + slot.LocalChildrenCount != ownChild ||
			(root != null && (root.IsRemoved || root.Parent != slot)) ||
			slot.GetComponent<Image>() == null || slot.GetComponent<LayoutController>() != null ||
			slot.GetComponent<UIController>() != null) return false;
		for (var r = parent; r != null; r = r.RectParent) {
			if (r.IsMask || r.Slot.GetComponent<Mask>() != null || (r.RectParent != null && r.RequiresGraphicChunk)) return false;
		}
		return true;
	}

	private sealed class Timeline {
		private readonly RectTransform parent, rootRect;
		private readonly Slot timeline;
		private readonly Canvas canvas;
		private readonly Queue<(RectTransform Rect, colorX Tint, double Born)> ticks = new();
		private double epoch, referenceTime;
		private float2 origin;
		private float speed;
		private int submittedCycle = -1;
		private GraphicsChunk chunk;
		internal bool Closed { get; private set; }
		internal Slot Root { get; }

		internal Timeline(RectTransform parent, double now) {
			this.parent = parent;
			timeline = parent.Slot;
			canvas = parent.Canvas;
			epoch = now;
			Root = timeline.AddLocalSlot("PFO_Timeline");
			try {
				rootRect = Root.AttachComponent<RectTransform>();
				// Include both one-unit overhangs in the stationary bounds used by ancestor picking.
				rootRect.OffsetMin.Value = new float2(-1, 0);
				rootRect.OffsetMax.Value = new float2(1, 0);
				Root.AttachComponent<GraphicChunkRoot>();
				canvas.OnLocalSubmissionFinished += Submitted;
			} catch {
				Root.Destroy();
				throw;
			}
		}

		internal void Add(double now, colorX tint) {
			if (now - epoch >= Duration) {
				epoch = now;
				foreach (var tick in ticks) {
					if (!tick.Rect.IsRemoved) Place(tick.Rect, tick.Born);
				}
			}
			CreateTick(Root, now, tint);
		}

		private void CreateTick(Slot host, double born, colorX tint, float? age = null) {
			var slot = host.AddSlot("Indicator", false);
			try {
				var rect = slot.AttachComponent<RectTransform>();
				slot.AttachComponent<Image>().Tint.Value = tint;
				if (age is float elapsed) {
					rect.OffsetMin.Value = new float2(-1, 0);
					rect.OffsetMax.Value = new float2(1, 0);
					rect.AnchorMin.TweenFromTo(new float2(elapsed / Duration, 0), new float2(1, 0), Duration - elapsed, CurvePreset.Linear);
					rect.AnchorMax.TweenFromTo(new float2(elapsed / Duration, 1), float2.One, Duration - elapsed, CurvePreset.Linear, null, slot.Destroy);
				} else {
					Place(rect, born);
					ticks.Enqueue((rect, tint, born));
				}
			} catch {
				slot.Destroy();
				throw;
			}
		}

		private void Place(RectTransform rect, double born) {
			float phase = (float)((epoch - born) / Duration);
			rect.AnchorMin.Value = new float2(phase, 0);
			rect.AnchorMax.Value = new float2(phase, 1);
			// Root is two units wider than the timeline. Cancel the added anchor distance.
			float left = -2f * phase;
			rect.OffsetMin.Value = new float2(left, 0);
			rect.OffsetMax.Value = new float2(left + 2f, 0);
		}

		private void Submitted(Canvas _) {
			if (Closed || Root.IsRemoved || parent.IsRemoved) return;
			try { ReadSubmission(); } catch (Exception e) {
				ReportFailure(e);
				Close(resumeNative: true);
			}
		}

		private void ReadSubmission() {
			if (parent.Canvas != canvas || !CanGroup(parent, Root)) {
				Close(resumeNative: true);
				return;
			}
			chunk = GetChunk(rootRect);
			if (chunk?.ChunkSlot == null || !chunk.IsEnabled) return;
			submittedCycle = canvas.UpdateCycleIndex;
			var area = parent.LocalCommitedRect;
			// Use a tick from this submission. A resize or rebase can still be queued behind it.
			foreach (var tick in ticks) {
				if (tick.Rect.IsRemoved || tick.Rect.RectParent != rootRect || tick.Rect.LocalCommitedRect.width <= 0f) continue;
				referenceTime = tick.Born;
				origin = new float2(area.x - tick.Rect.LocalCommitedRect.Center.x, area.y);
				speed = area.width / Duration;
				Move(parent.World.Time.WorldTime);
				return;
			}
			submittedCycle = -1;
		}

		private void Move(double now) {
			var offset = origin + new float2((float)(now - referenceTime) * speed, 0);
			chunk.ChunkSlot.LocalPosition = offset;
			SetPickOffset(chunk, offset);
		}

		internal void Update(double now, bool native) {
			if (Closed) return;
			if (Root.IsRemoved || parent.IsRemoved) { Close(); return; }
			if (native || parent.Canvas != canvas) { Close(resumeNative: true); return; }
			while (ticks.TryPeek(out var oldest) && (oldest.Rect.IsRemoved || now - oldest.Born >= Duration)) {
				ticks.Dequeue();
				if (!oldest.Rect.IsRemoved) oldest.Rect.Slot.Destroy();
			}
			if (ticks.Count == 0) { Close(); return; }
			// While UIX computes its offsets off-thread, its next submission resumes motion.
			if (Root.IsActive && submittedCycle == canvas.UpdateCycleIndex && chunk?.ChunkSlot is { IsRemoved: false })
				Move(now);
		}

		internal void Close(bool resumeNative = false) {
			if (Closed) return;
			Closed = true;
			canvas.OnLocalSubmissionFinished -= Submitted;
			if (Active.TryGetValue(timeline, out var current) && current == this) Active.Remove(timeline);
			try {
				if (!resumeNative || parent.IsRemoved || Root.IsRemoved) return;
				double now = parent.World.Time.WorldTime;
				foreach (var tick in ticks) {
					float age = (float)(now - tick.Born);
					if (tick.Rect.IsRemoved || age >= Duration) continue;
					CreateTick(timeline, tick.Born, tick.Tint, age);
				}
			} catch (Exception e) { ReportFailure(e); } finally { DestroyRoot(); }
		}

		private void DestroyRoot() {
			try {
				if (!Root.IsRemoved && !timeline.World.IsDisposed && !timeline.World.IsDestroyed) Root.Destroy();
			} catch (Exception e) { ReportFailure(e); }
		}
	}
}

// A short-lived overlay on top of the connector. The connector's own Image belongs to the node's owner and may be
// driven, so it is never written. A tube connector's stub is lit instead, on the wire point where the stub sits.
internal sealed class WirePulseConnectorFlash {
	internal const string SlotName = "PFO_ConnectorFlash";
	internal const string Tag = "ProtoFluxOverhaul.ImpulseVisualizer.ConnectorFlash";
	private const float Fade = 0.18f;
	private const double Lifetime = 0.2;
	private const float VisibleAlpha = 0.01f;
	private const int IndividualFlashes = 3;
	private const int MaximumSpareFlashes = 32;
	private readonly Dictionary<Slot, (Slot Overlay, double End, CanvasFlash Reusable)> active = new();
	private readonly Queue<CanvasFlash> spare = new();
	private readonly List<BurstFade> fades = new();
	private int burstUpdate = -1, flatCount;
	private Slot storage;

	// Matching flashes share one animated material across canvases. Changing vertex alpha every frame would
	// force UIX to rebuild their meshes.
	private sealed class BurstFade {
		internal readonly Slot Slot;
		internal readonly int Update;
		internal readonly double End;
		internal readonly UI_UnlitMaterial Material;
		private readonly Sync<float> opacity;

		private BurstFade(Slot slot, Sidedness sidedness, double end) {
			Slot = slot;
			Update = slot.World.Time.LocalUpdateIndex;
			End = end;
			Material = slot.AttachComponent<UI_UnlitMaterial>();
			Material.Sidedness.Value = sidedness;
			var tint = slot.AttachComponent<ValueGradientDriver<colorX>>();
			tint.AddPoint(0, colorX.White.SetA(0));
			tint.AddPoint(1, colorX.White);
			tint.Target.Target = Material.Tint;
			opacity = tint.Progress;
			opacity.Value = 1;
			// Publish the current opacity before the endpoint samplers' normal common updates.
			WirePulseVisuals.DriveAtConstantSpeed(slot, opacity, 0f, 1f / Fade).UpdateOrder = -1;
		}

		internal static BurstFade Create(World world, Sidedness sidedness, double end) {
			var slot = world.RootSlot.AddSlot("PFO_ConnectorFlashFade", persistent: false);
			try {
				slot.DestroyWhenUserLeaves(world.LocalUser);
				return new BurstFade(slot, sidedness, end);
			} catch {
				slot.Destroy();
				throw;
			}
		}

		internal void Bind(Image image, colorX bright) {
			image.Material.Target = Material;
			image.Tint.Value = bright;
			// Old PFO reads the vertex alpha directly. Keep each rect steady until the stock material
			// clips it, then clear it. A stock copy retains its own sampler; a missing source reads zero.
			var visible = image.Slot.AttachComponent<ValueGradientDriver<colorX>>();
			visible.Interpolate.Value = false;
			visible.Progress.Value = 1;
			visible.AddPoint(0, bright.SetA(0));
			visible.AddPoint(float.BitIncrement(VisibleAlpha / bright.a), bright);
			visible.Target.Target = image.Tint;
			var sample = image.Slot.AttachComponent<ValueDriver<float>>();
			sample.ValueSource.Target = opacity;
			sample.DriveTarget.Target = visible.Progress;
		}
	}

	private sealed class CanvasFlash(Slot slot) {
		internal readonly Slot Slot = slot;
		internal readonly ConstantLerpValue<colorX> Fade = slot.AttachComponent<ConstantLerpValue<colorX>>();
		internal readonly RectTransform Rect = slot.AttachComponent<RectTransform>();
		internal readonly Image Image = slot.AttachComponent<Image>();
		internal readonly UI_UnlitMaterial Material = slot.AttachComponent<UI_UnlitMaterial>();

		internal bool Intact => !Slot.IsRemoved && !Rect.IsRemoved && !Image.IsRemoved && !Fade.IsRemoved && !Material.IsRemoved;

		internal static CanvasFlash Create(Slot host) {
			var overlay = host.AddLocalSlot(SlotName);
			try {
				return new CanvasFlash(overlay);
			} catch {
				overlay.Destroy();
				throw;
			}
		}
	}

	internal int Count => active.Count + fades.Count;

	internal void Show(Slot point, bool networked) {
		var connector = Connector(point);
		if (connector == null || connector.IsRemoved) return;
		var tube = ConnectorMesh.Find(point)?.GetComponent<TubeWireMesh>();
		var host = tube != null ? point : connector.Slot;
		// A networked flash that is still visible covers a local request, even if this client made it. Only networked
		// pulses create networked flashes, which keeps them within the pulse budget.
		if (!networked && HasNetworkedFlash(host)) return;
		var world = host.World;
		double end = world.Time.WorldTime + Lifetime;
		// Several wires can arrive at one connector in the same update. Every peer
		// already has the same fade, including its start time, sprite and endpoint.
		if (networked && active.TryGetValue(host, out var current) && current.End == end
			&& !current.Overlay.IsRemoved && !current.Overlay.IsLocalElement && current.Overlay.Parent == host) {
			ToolFeedback.PulseConnector(point, true);
			return;
		}
		if (active.Remove(host, out var previous)) Retire(previous.Overlay, previous.Reusable);
		var canvas = tube == null ? connector.RectTransform?.Canvas : null;
		var flat = !networked && canvas != null ? TakeSpare(host) ?? CanvasFlash.Create(host) : null;
		var overlay = flat?.Slot ?? (networked ? host.AddSlot(SlotName, persistent: false) : host.AddLocalSlot(SlotName));
		overlay.Tag = Tag;
		active.Add(host, (overlay, end, flat));
		if (networked) overlay.DestroyWhenUserLeaves(world.LocalUser);
		ToolFeedback.PulseConnector(point, networked);
		var bright = new colorX(5f, 5f, 5f, connector.Tint.Value.a);
		if (tube != null) {
			var material = WireAtlas.Overlay(overlay);
			// Sample the stub's own atlas cell. Read Materials directly because the Material getter can modify
			// another user's empty list.
			var renderer = tube.Slot.GetComponent<MeshRenderer>();
			if (renderer?.Materials.Count > 0 && WireAtlas.Strip(renderer.Materials[0]) is { Texture: { } strip } placed) {
				material.Texture.Target = strip;
				material.TextureScale.Value = placed.Scale.Value;
				material.TextureOffset.Value = placed.Offset.Value;
			}
			material.TintColor.Value = bright;
			overlay.AttachMesh(tube, material);
			WirePulseVisuals.DriveAtConstantSpeed(overlay, material.TintColor, bright.SetA(0), bright.a / Fade);
			return;
		}
		if (flat == null) overlay.AttachComponent<RectTransform>();
		var image = flat?.Image ?? overlay.AttachComponent<Image>();
		// A temporary material plus a sprite leaves a property block on the canvas after every flash.
		// Sample borderless sprites through the material, including stock aspect-fitted connectors.
		var sprite = connector.Sprite.Target;
		var fill = connector.FillRect.Value;
		var atlas = canvas != null && sprite is SpriteProvider provider && provider.Borders.Value == float4.Zero ? provider : null;
		var texture = atlas?.Texture.Target;
		var uv = texture == null ? new Rect(0, 0, 1, 1) : atlas.Rect.Value;
		if (texture != null && connector.PreserveAspect.Value && !Fit(connector, texture, uv, ref fill)) {
			texture = null;
			uv = new Rect(0, 0, 1, 1);
		}
		if (texture != null) {
			if (connector.FlipHorizontally.Value) uv.x = 1 - uv.x - uv.width;
			if (connector.FlipVertically.Value) uv.y = 1 - uv.y - uv.height;
		}
		image.Sprite.Target = texture == null ? sprite : null;
		image.PreserveAspect.Value = connector.PreserveAspect.Value;
		image.FlipHorizontally.Value = connector.FlipHorizontally.Value;
		image.FlipVertically.Value = connector.FlipVertically.Value;
		image.NineSliceSizing.Value = connector.NineSliceSizing.Value;
		image.FillRect.Value = fill;
		image.InteractionTarget.Value = false;
		if (networked && canvas != null && bright.a is > VisibleAlpha and <= 1f && TryBurst(canvas, end, texture, uv) is { } burst) {
			Place(burst.Material, texture, uv);
			burst.Bind(image, bright);
			return;
		}
		var tint = image.Tint;
		// Fade local flashes in the shader. Older peers read vertex alpha to detect overlap on networked
		// flashes.
		if (flat != null) {
			var material = flat.Material;
			Place(material, texture, uv);
			material.Sidedness.Value = CanvasSidedness(canvas);
			image.Material.Target = material;
			image.Tint.Value = bright.SetA(1f);
			tint = material.Tint;
			bright = colorX.White.SetA(bright.a);
		} else if (texture != null) {
			image.Material.Target = Surface(overlay, CanvasSidedness(canvas), atlas, texture, uv);
		}
		tint.Value = bright;
		WirePulseVisuals.DriveAtConstantSpeed(overlay, tint, bright.SetA(0), bright.a / Fade, flat?.Fade);
	}

	// UIX fits the sprite inside the filled rect. Leave unknown dimensions to its layout pass.
	private static bool Fit(Image connector, IAssetProvider<ITexture2D> texture, Rect uv, ref Rect fill) {
		if (texture.Asset == null) return false;
		var area = connector.RectTransform.LocalCommitedRect.size * fill.size;
		var size = (float2)texture.Asset.Size * uv.size;
		if (area.x <= 0 || area.y <= 0 || size.x <= 0 || size.y <= 0) return false;
		float ratio = (size.x * area.y) / (size.y * area.x);
		if (ratio == 1) return true;
		var fitted = fill.size * new float2(Math.Min(ratio, 1f), Math.Min(1f / ratio, 1f));
		fill = new Rect(fill.position + (fill.size - fitted) * .5f, fitted);
		return true;
	}

	// Individual networked flashes fade their vertices. Reuse the static material for the lifetime
	// of our connector pack. Other people's custom sprites never get components attached to them.
	private static UI_UnlitMaterial Surface(Slot overlay, Sidedness side, SpriteProvider sprite, IAssetProvider<ITexture2D> texture, Rect uv) {
		var world = overlay.World;
		var pack = FavoriteTemplates.Get(world, TemplateKind.Connector);
		UI_UnlitMaterial material;
		if (pack?.ConnectorAtlas == texture && sprite.Slot == pack.SharedSlot()) {
			foreach (var component in sprite.Slot.Components)
				if (component is UI_UnlitMaterial cached && Matches(cached, side, texture, uv)) return cached;
			material = sprite.Slot.AttachComponent<UI_UnlitMaterial>();
		} else if (world.KeyOwner("NodeConnector_Flow") == sprite && uv.size == float2.One && uv.position == float2.Zero) {
			material = SharedAssets.GetShared<UI_UnlitMaterial>(world, "PFO_FlowFlash_" + side, "Materials", out bool apply);
			if (!apply && Matches(material, side, texture, uv)) return material;
		} else material = overlay.AttachComponent<UI_UnlitMaterial>();
		material.Sidedness.Value = side;
		Place(material, texture, uv);
		return material;
	}

	private static bool Matches(UI_UnlitMaterial material, Sidedness side, IAssetProvider<ITexture2D> texture, Rect uv) =>
		!material.IsRemoved && material.Sidedness.Value == side && material.Texture.Target == texture &&
		material.TextureScale.Value == uv.size && material.TextureOffset.Value == uv.position;

	private static void Place(UI_UnlitMaterial material, IAssetProvider<ITexture2D> texture, Rect uv) {
		material.Texture.Assign(texture);
		material.TextureScale.Assign(uv.size);
		material.TextureOffset.Assign(uv.position);
	}

	private static Sidedness CanvasSidedness(Canvas canvas) => canvas.DefaultCulling.Value switch {
		Culling.Front => Sidedness.Back,
		Culling.Back => Sidedness.Front,
		_ => Sidedness.Double
	};

	private BurstFade TryBurst(Canvas canvas, double end, IAssetProvider<ITexture2D> texture, Rect uv) {
		int update = canvas.World.Time.LocalUpdateIndex;
		if (update != burstUpdate) {
			burstUpdate = update;
			flatCount = 0;
		}
		if (++flatCount <= IndividualFlashes) return null;
		var side = CanvasSidedness(canvas);
		for (int i = fades.Count - 1; i >= 0 && fades[i].Update == update; i--) {
			var fade = fades[i];
			if (!fade.Slot.IsRemoved && Matches(fade.Material, side, texture, uv)) return fade;
		}
		var created = BurstFade.Create(canvas.World, side, end);
		fades.Add(created);
		return created;
	}

	internal static bool HasFade(Slot slot) => slot.GetComponent<ConstantLerpValue<colorX>>() != null ||
		slot.GetComponent<ValueGradientDriver<colorX>>() is { } visibility && slot.GetComponent<Image>() is { } image &&
		visibility.Target.Target == image.Tint && slot.GetComponent<ValueDriver<float>>()?.DriveTarget.Target == visibility.Progress;

	// UIX unregisters a reparented rect after its old canvas finishes computing. Until then a fresh flash can
	// render on the new canvas sooner. Keep retired rects outside every node, with their animation stopped.
	private CanvasFlash TakeSpare(Slot host) {
		for (int remaining = spare.Count; remaining > 0; remaining--) {
			var flash = spare.Dequeue();
			if (!flash.Intact) {
				if (!flash.Slot.IsRemoved) flash.Slot.Destroy();
				continue;
			}
			if (flash.Rect.Canvas is { } previous) {
				if (previous.IsRemoved || !previous.Enabled || !previous.Slot.IsActive) flash.Slot.Destroy();
				else spare.Enqueue(flash);
				continue;
			}
			flash.Slot.SetParent(host, keepGlobalTransform: false);
			return flash;
		}
		return null;
	}

	private void Retire(Slot overlay, CanvasFlash flash) {
		if (overlay.IsRemoved) return;
		if (flash == null || !flash.Intact || spare.Count >= MaximumSpareFlashes) {
			overlay.Destroy();
			return;
		}
		if (storage == null || storage.IsRemoved) {
			var root = overlay.World.RootSlot;
			if (root.GetComponent<Canvas>() != null) {
				overlay.Destroy();
				return;
			}
			storage = root.AddLocalSlot("PFO_IdleConnectorFlashes");
			storage.ActiveSelf = false;
		}
		flash.Fade.Value.ReleaseLink();
		overlay.SetParent(storage, keepGlobalTransform: false);
		flash.Image.Sprite.Target = null;
		flash.Material.Texture.Target = null;
		spare.Enqueue(flash);
	}

	// The connector's Image is on the wire point or up to two slots above it.
	internal static Image Connector(Slot point) {
		Image connector = null;
		for (int i = 0; i < 3 && point != null && connector == null; i++, point = point.Parent)
			connector = point.GetComponent<Image>();
		return connector;
	}

	// Each client fades its own copy, so a spent overlay is transparent here and doesn't count. That covers duplicated
	// copies and overlays whose destroy hasn't arrived yet.
	private static bool HasNetworkedFlash(Slot host) => host.World.Session != null && host.FindChild(static child => !child.IsLocalElement
		&& (child.Tag == Tag || (child.Name == SlotName && !child.PersistentSelf && child.GetComponent<DestroyOnUserLeave>() != null
			&& child.GetComponent<ConstantLerpValue<colorX>>() != null))
		&& (child.GetComponent<Image>()?.Tint.Value.a > VisibleAlpha || child.GetComponent<UnlitMaterial>()?.TintColor.Value.a > VisibleAlpha), 0) != null;

	internal void Update(double now, bool pulsesInFlight) {
		foreach (var (host, flash) in active) {
			// A local flash is removed once a networked one arrives.
			if (now < flash.End && !flash.Overlay.IsRemoved && !(flash.Overlay.IsLocalElement && HasNetworkedFlash(host))) continue;
			Retire(flash.Overlay, pulsesInFlight ? flash.Reusable : null);
			active.Remove(host);
		}
		for (int i = fades.Count - 1; i >= 0; i--) {
			var fade = fades[i];
			if (!fade.Slot.IsRemoved && now < fade.End) continue;
			if (!fade.Slot.IsRemoved) fade.Slot.Destroy();
			fades.RemoveAt(i);
		}
		if (!pulsesInFlight) ClearSpare();
	}

	internal void Clear() {
		foreach (var flash in active.Values)
			if (!flash.Overlay.IsRemoved) flash.Overlay.Destroy();
		active.Clear();
		foreach (var fade in fades)
			if (!fade.Slot.IsRemoved) fade.Slot.Destroy();
		fades.Clear();
		burstUpdate = -1;
		ClearSpare();
	}

	private void ClearSpare() {
		if (storage == null) return;
		if (!storage.IsRemoved) storage.Destroy();
		storage = null;
		spare.Clear();
	}
}
