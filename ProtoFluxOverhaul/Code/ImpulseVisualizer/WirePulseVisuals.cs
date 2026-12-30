using System.Collections.Concurrent;
using System.Runtime.InteropServices;

using Elements.Assets;

using ProtoFlux.Core;

using Renderite.Shared;

namespace ProtoFluxOverhaul;

// Each client coalesces overlapping pulses using the same publisher priority.
internal static class WirePulseVisuals {
	private sealed class Pulse {
		internal Slot Slot;
		internal ProtoFluxWireManager Wire;
		internal WirePath Path;
		internal Slot Receiver;
		internal Slot Receipt;
		internal UnlitMaterial Material;
		internal LocalOverlay Reusable;
		internal ConstantLerpValue<float2> Direct;
		internal ValueGradientDriver<float2> Motion;
		internal double Start, NextRetarget;
		internal float Duration, UvStart, UvSpan, RowScale, RowOffset;
		internal bool Shared, FlashOnArrival;

		internal float2 At(float progress) => new(TextureOffset(UvSpan, UvStart, progress), RowOffset);

		// A template change removes the image but the receiving connector still flashes on arrival.
		internal void RemoveImage() {
			if (Slot is { IsRemoved: false }) Slot.Destroy();
			Slot = null;
			Material = null;
			Reusable = null;
			Direct = null;
			Motion = null;
			Path = null;
		}
	}

	internal static void RefreshIndicator(World world) {
		if (!States.TryGetValue(world, out var state) || world.IsDisposed || world.IsDestroyed) return;
		var template = FavoriteTemplates.Get(world, TemplateKind.Wire);
		bool pictures = Config.GetValue(WIRE_PULSE_PROFILE_PICTURE) ||
			(template == null && !FavoriteTemplates.HasPick(world, TemplateKind.Wire));
		if (state.Template != template || state.UsePictures != pictures) {
			foreach (var pulse in state.Pulses) pulse.RemoveImage();
			state.UsePictures = pictures;
			ClearSpare(state);
			ReleasePeerLoader(state);
		}
		if (state.Template != template) {
			state.Template = template;
			state.Texture = null;
			if (template?.WireStrip is { IsRemoved: false } strip && SharedAssets.CanShare(world, strip.URL.Value)) {
				// The source can be unused, especially with just the visualizer installed.
				var loader = template.Assets.AttachComponent<AssetLoader<ITexture2D>>();
				loader.Asset.Target = strip;
				loader.Asset.Changed += _ => {
					if (strip.Asset != null) world.RunSynchronously(() => {
						if (state.Template == template && !template.Holder.IsRemoved) RefreshIndicator(world);
					});
				};
			}
		}
		if (!WirePulseTrace.Enabled || world.LocalUser == null) return;
		// Read the actual dimensions. A five-row, missing or still-loading strip supplies only flashes.
		if (state.Texture is not { IsRemoved: false } && template?.WireStrip is { IsRemoved: false, Asset: Texture2D { Size: var size } } source
			&& size.x > 0 && MathF.Round(size.y / (float)size.x) == WireAtlas.IndicatorRows && SharedAssets.CanShare(world, source.URL.Value)) {
			state.Texture = template.SharedSlot().AttachComponent<StaticTexture2D>();
			SharedAssets.ApplyTextureSettings(state.Texture, source.URL.Value);
			template.Assets.AttachComponent<AssetLoader<ITexture2D>>().Asset.Target = state.Texture;
		}
		if (!state.Snapshot.HasSharedWire || world.Session == null) return;
		var texture = PictureOf(world, state, world.LocalUser) ?? state.Texture;
		if (texture is not { IsRemoved: false }) {
			ReleasePeerLoader(state);
			return;
		}
		if (state.PeerLoader is not { IsRemoved: false }) {
			var slot = SharedAssets.GetUserAssetsSlot(world, "Materials").AddSlot("PFO_ImpulseIndicatorLoader", false);
			slot.DestroyWhenUserLeaves(world.LocalUser);
			state.PeerLoader = slot.AttachComponent<AssetLoader<ITexture2D>>();
		}
		state.PeerLoader.Asset.Assign(texture);
	}

	private static void ReleasePeerLoader(State state) {
		if (state.PeerLoader is { IsRemoved: false } loader) loader.Slot.Destroy();
		state.PeerLoader = null;
	}

	// A clamped profile picture needs a transparent frame to keep the edge pixels off the rest of the wire.
	private static void Frame(World world, UnlitMaterial material) {
		material.MaskTexture.Target = SquareMask(world);
		material.MaskScale.DriveFrom(material.TextureScale);
		material.MaskOffset.DriveFrom(material.TextureOffset);
	}

	// Keep the transparent clamp border sharp. Mipmaps smear the image along the wire.
	private static GridTexture SquareMask(World world) {
		var mask = SharedAssets.GetShared<GridTexture>(world, "PFO_SquareMask", "Materials", out bool apply);
		if (apply) {
			mask.Size.Value = new int2(64, 64);
			mask.BackgroundColor.Value = colorX.White;
			mask.Grids.Clear();
			var border = mask.Grids.Add();
			border.Spacing.Value = new int2(63, 63);
			border.Offset.Value = int2.Zero;
			border.Width.Value = int2.One;
			border.LineColor.Value = colorX.Clear;
			mask.WrapModeU.Value = TextureWrapMode.Clamp;
			mask.WrapModeV.Value = TextureWrapMode.Clamp;
		}
		// Masks made by earlier versions are still in saved and running worlds.
		if (mask.Mipmaps.Value) mask.Mipmaps.Value = false;
		return mask;
	}

	// Only the world thread touches textures. A lookup can finish after the user leaves.
	private sealed class Picture(string id) {
		internal readonly string Id = id;
		internal Task<(Uri Url, long Retry)> Lookup;
		internal StaticTexture2D Texture;
		internal Uri Url;
	}

	private static readonly ConditionalWeakTable<User, Picture> Pictures = new();
	private static int pictureLookupFailed;

	private static StaticTexture2D PictureOf(World world, State state, User executor) {
		if (!state.UsePictures || executor is not { IsRemoved: false } || executor.World != world) return null;
		string id = executor.UserID;
		if (!Pictures.TryGetValue(executor, out var picture) || picture.Id != id) {
			picture = new(id);
			Pictures.AddOrUpdate(executor, picture);
		}
		if (picture.Texture is { IsRemoved: false } existing) return existing.URL.Value == picture.Url ? existing : null;
		if (executor.IsLocalUser) {
			Uri.TryCreate(world.Engine.Cloud.CurrentUser?.Profile?.IconUrl, UriKind.Absolute, out picture.Url);
		} else {
			if (picture.Lookup == null || (picture.Lookup.IsCompletedSuccessfully && Environment.TickCount64 >= picture.Lookup.Result.Retry))
				picture.Lookup = LookUpPicture(world.Engine, id);
			if (!picture.Lookup.IsCompletedSuccessfully) return null;
			picture.Url = picture.Lookup.Result.Url;
		}
		if (!SharedAssets.TrustedUrl(picture.Url)) return null;
		var texture = SharedAssets.GetShared<StaticTexture2D>(world, "PFO_ImpulsePicture_" + id, "Materials", out bool apply);
		if (apply || texture.URL.Value != picture.Url) SharedAssets.ApplyTextureSettings(texture, picture.Url);
		return picture.Texture = texture;
	}

	private static async Task<(Uri, long)> LookUpPicture(Engine engine, string id) {
		if (id is not { Length: > 2 } || !id.StartsWith("U-", StringComparison.Ordinal) || id != Uri.EscapeDataString(id))
			return (null, long.MaxValue);
		try {
			var result = await engine.Cloud.Users.GetUserCached(id).ConfigureAwait(false);
			if (result?.IsOK == true) {
				Uri.TryCreate(result.Entity?.Profile?.IconUrl, UriKind.Absolute, out var url);
				return (url, long.MaxValue);
			}
		} catch (Exception e) {
			Logger.ErrorOnce(ref pictureLookupFailed, "Failed to look up a profile picture for wire pulses", e);
		}
		return (null, Environment.TickCount64 + 60_000);
	}

	internal static float Duration(float value) => float.IsFinite(value) ? Math.Clamp(value, 0.1f, 5f) : 2f;
	private const int MaximumPerWire = 32;
	private static int PerWire => Math.Clamp(Config.GetValue(WIRE_PULSES_PER_WIRE), 1, MaximumPerWire);
	internal static float TextureOffset(float uvSpan, float uvStart, float progress)
		=> 1f - (Travel(uvSpan) * progress) - (uvStart * Math.Sign(uvSpan));
	private static float Travel(float uvSpan) => Math.Abs(uvSpan) + 1f;
	private static float Overlap(float uvSpan) => Travel(uvSpan) / PerWire;
	// The impulse wire's mesh UVs cover its atlas band, the bottom fifth. The row scale stretches that over the indicator.
	private static float2 Scale(float uvSpan, float rowScale) => new(Math.Sign(uvSpan), rowScale);

	// Each queue validates the receipt on the world thread immediately before delivery.
	private static void Spawn(World world, State state, ProtoFluxWireManager wire, float duration, bool sequential, User executor, Slot receipt, bool fromQueue = false) {
		if (world.LocalUser == null || state.Pulses.Count >= MaximumActive || receipt == null) return;
		double now = world.Time.WorldTime;
		// Tight loops coalesce into evenly spaced pulses instead of stacking on one wire.
		if (state.LastStart.TryGetValue(wire, out double last) && now - last < duration / PerWire) return;
		// A wire template can make the renderer draw another mesh, a tube, instead of the engine's strip.
		var (wireRenderer, wireStrip) = WireAtlas.Parts(wire);
		var mesh = wireRenderer?.Mesh.Target as WireMeshBase ?? wireStrip;
		if (world.Session != null && !wire.Slot.IsLocalElement && mesh is { IsLocalElement: true } && wireStrip is { IsLocalElement: false })
			mesh = wireStrip;
		if (mesh == null) return;
		var path = Paths.GetValue(mesh, static key => new WirePath(key));
		if (!path.Read(world.Time.LocalUpdateIndex, out float uvStart, out float uvSpan)) return;
		float offset = TextureOffset(uvSpan, uvStart, 0);
		// Another client's pulse for this impulse can already be here, when the trigger came from that client.
		bool networked = world.Session != null && !wire.Slot.IsLocalElement && !mesh.IsLocalElement;
		if (Superseded(wire, null, offset, uvSpan, networked)) return;
		if (networked && ((!fromQueue && state.Waiting.Count != 0) || !CanPublish(state, now))) {
			// Keep one pending indication per wire. A hot loop can't displace quiet wires from the queue.
			var receiver = wire.ConnectPoint.Target;
			bool waiting = state.WaitingWires.TryGetValue(wire, out var queued);
			if (waiting && queued.Receiver == receiver && queued.Receipt == receipt) return;
			if (!waiting && state.Waiting.Count >= MaximumPending) return;
			state.WaitingWires[wire] = (receiver, duration, sequential, receipt, executor);
			if (!waiting) {
				state.Waiting.Enqueue(wire);
				EnsureTicking(world, state);
			}
			return;
		}
		var picture = PictureOf(world, state, executor);
		var texture = picture ?? state.Texture;
		var pulse = new Pulse {
			Wire = wire,
			Receiver = wire.ConnectPoint.Target,
			Receipt = receipt,
			Start = now,
			Duration = duration,
			Shared = networked,
			FlashOnArrival = sequential
		};
		if (texture is { IsRemoved: false }) {
			pulse.Path = path;
			pulse.UvStart = uvStart;
			pulse.UvSpan = uvSpan;
			// Stock output strips run top to bottom. A styled strip is already flipped by Wires.
			float height = picture == null ? 1f / WireAtlas.IndicatorRows : 1f;
			bool flip = mesh is StripeWireMesh && mesh.UVScale.Value.y > 0;
			pulse.RowScale = (flip ? -height : height) * WireAtlas.EngineRows;
			pulse.RowOffset = flip ? height : 0;
			Draw(world, state, pulse, wireRenderer, texture, picture != null, offset);
		}
		state.Pulses.Add(pulse);
		state.LastStart[wire] = now;
		if (networked) {
			state.Tokens--;
			state.Networked++;
		}
		state.Flashes.Show(wire.Slot, networked);
		if (!sequential) state.Flashes.Show(pulse.Receiver, networked);
		EnsureTicking(world, state);
	}

	private static void Draw(World world, State state, Pulse pulse, MeshRenderer wireRenderer, StaticTexture2D texture, bool picture, float offset) {
		var wire = pulse.Wire;
		var mesh = pulse.Path.Mesh;
		var wireTemplate = state.Template;
		bool networked = pulse.Shared;
		// Only recycle plain local overlays with one submesh and no mask drivers.
		bool reusable = world.Session == null && state.Pulses.Count > 0 && !picture && wireTemplate?.MasksImpulse != true
			&& mesh.Asset?.Data?.SubmeshCount == 1;
		var spare = reusable ? TakeSpare(state, wire.Slot) : null;
		var slot = spare?.Slot ?? (networked ? wire.Slot.AddSlot(SlotName, persistent: false) : wire.Slot.AddLocalSlot(SlotName));
		slot.Tag = PulseTag;
		pulse.Slot = slot;
		try {
			if (networked) slot.DestroyWhenUserLeaves(world.LocalUser);
			var material = pulse.Material = spare?.Material ?? WireAtlas.Overlay(slot);
			material.Texture.Target = texture;
			// Preserve UV density so the pulse keeps its size on long wires.
			material.TextureScale.Value = Scale(pulse.UvSpan, pulse.RowScale);
			material.TextureOffset.Value = new float2(offset, pulse.RowOffset);
			if (picture) Frame(world, material);
			// Follow the wire UVs and scrolling. A white mask preserves pulse brightness.
			else if (wireTemplate is { MasksImpulse: true } template
				&& WireAtlas.Strip(wireRenderer?.Material.Target) is { Texture: { } strip } placed
				&& (template.ImpulseMask ?? strip) is var mask
				&& !(networked && (mask.IsLocalElement || placed.Offset.IsLocalElement
					|| (mask is StaticTexture2D maskTexture && !SharedAssets.CanShare(world, maskTexture.URL.Value))))) {
				material.MaskTexture.Target = mask;
				material.MaskScale.Value = placed.Scale.Value;
				material.MaskOffset.DriveFrom(placed.Offset);
			}
			if (spare != null) {
				spare.Renderer.Mesh.Target = mesh;
				pulse.Reusable = spare;
			} else {
				var renderer = slot.AttachMesh(mesh, material);
				if (reusable) pulse.Reusable = new LocalOverlay(slot, renderer, material);
			}
			if (networked) StartSharedMotion(pulse, offset);
		} catch {
			slot.Destroy();
			throw;
		}
	}

	private static void StartSharedMotion(Pulse pulse, float start) {
		var end = pulse.At(1);
		float travel = Travel(pulse.UvSpan);
		float speed = travel / pulse.Duration;
		float magnitude = Math.Max(Math.Abs(start), Math.Abs(end.x));
		// Keep each viewer's clock through sequential path edits. Switching mid-flight
		// would reset faster viewers to the publisher's last frame. Large UVs can
		// also stall a direct lerp through rounding or overflow of squared distance.
		if (pulse.FlashOnArrival || MathF.BitIncrement(magnitude) - magnitude > speed / 32768 || travel > 1e18f) {
			StartGradient(pulse, 0);
			return;
		}
		pulse.Direct = DriveAtConstantSpeed(pulse.Slot, pulse.Material.TextureOffset, end, speed);
	}

	private static void StartGradient(Pulse pulse, float progress) {
		var motion = pulse.Motion = pulse.Slot.AttachComponent<ValueGradientDriver<float2>>();
		motion.AddPoint(0, pulse.At(0));
		motion.AddPoint(1, pulse.At(1));
		motion.Progress.Value = progress;
		motion.Target.Target = pulse.Material.TextureOffset;
		DriveAtConstantSpeed(pulse.Slot, motion.Progress, 1f, 1 / pulse.Duration);
	}

	internal static ConstantLerpValue<T> DriveAtConstantSpeed<T>(Slot slot, IField<T> target, T end, float speed, ConstantLerpValue<T> driver = null) {
		driver ??= slot.AttachComponent<ConstantLerpValue<T>>();
		driver.TargetValue.Value = end;
		driver.Speed.Value = speed;
		driver.Value.Target = target;
		return driver;
	}

	// World time includes long frames, but ConstantLerpValue caps each step. Restore the
	// missing part on the publisher's next driver write without changing peers' speeds.
	private static T CatchUp<T>(T value, IField<T> target) {
		((Sync<T>)target).LocalFilter = null;
		var time = target.World.Time;
		return target.ActiveLink?.Parent is ConstantLerpValue<T> driver
			? Coder<T>.ConstantLerp(value, driver.TargetValue.Value, (time.RawDelta - time.Delta) * driver.Speed.Value)
			: value;
	}

	private static bool Advance(State state, Pulse pulse, double now, int update, PulseOwnership.Routes routes) {
		var wire = pulse.Wire;
		// A moved endpoint keeps its pulse. A reconnected wire has a different receiver.
		if (wire.IsRemoved || wire.ConnectPoint.Target != pulse.Receiver) return false;
		if (pulse.Slot == null) {
			if (now - pulse.Start < pulse.Duration) return true;
			if (pulse.FlashOnArrival && PulseOwnership.FindReceipt(wire, routes) == pulse.Receipt)
				state.Flashes.Show(pulse.Receiver, pulse.Shared);
			return false;
		}
		if (pulse.Slot.IsRemoved || pulse.Path.Mesh.IsRemoved) return false;
		double age = now - pulse.Start;
		// If a frame passes both arrival and expiry, keep the local endpoint
		// visible for one update. Shared drivers retain their original lifetime.
		bool arrival = pulse.FlashOnArrival && age >= pulse.Duration;
		if (!arrival && age >= pulse.Duration + 0.1) return false;
		// Throttle shared path edits, except when reversing U would flip the indicator.
		if (!arrival && pulse.Shared && now < pulse.NextRetarget && (pulse.Path.Mesh.UVScale.Value.x < 0) == (pulse.UvSpan < 0)) return true;
		if (PulseOwnership.FindReceipt(wire, routes) != pulse.Receipt) return false;
		if (arrival) {
			pulse.FlashOnArrival = false;
			state.Flashes.Show(pulse.Receiver, pulse.Shared);
			if (pulse.Shared && age >= pulse.Duration + 0.1) return false;
		}
		if (pulse.Shared) {
			pulse.NextRetarget = now + RetargetInterval;
			if (age > 0 && wire.World.Time.RawDelta > TimeController.MAX_TIMESTEP) {
				if (pulse.Motion != null) pulse.Motion.Progress.LocalFilter ??= CatchUp;
				else pulse.Material.TextureOffset.LocalFilter ??= CatchUp;
			}
		}
		float progress = (float)Math.Min(age / pulse.Duration, 1);
		if (pulse.Path.Read(update, out float uvStart, out float uvSpan)
			&& (uvStart != pulse.UvStart || uvSpan != pulse.UvSpan)) {
			// Length and translation change the animated offset. Only a reversal changes the texture scale.
			if (Math.Sign(uvSpan) != Math.Sign(pulse.UvSpan)) {
				pulse.Material.TextureScale.Value = Scale(uvSpan, pulse.RowScale);
				// A moved endpoint can rebuild the mesh one update after the UV reversal.
				pulse.NextRetarget = now;
			}
			// Preserve the driver progress through retargets, including meshes rebuilt every update.
			float oldStart = pulse.UvStart, oldSpan = pulse.UvSpan;
			pulse.UvStart = uvStart;
			pulse.UvSpan = uvSpan;
			if (pulse.Direct is { } direct) {
				float at = (TextureOffset(oldSpan, oldStart, 0) - pulse.Material.TextureOffset.Value.x) / Travel(oldSpan);
				direct.Value.Target = null;
				direct.Destroy();
				pulse.Direct = null;
				StartGradient(pulse, Math.Clamp(Math.Max(at, progress), 0f, 1f));
			} else if (pulse.Motion != null) {
				pulse.Motion.Points[0].Value.Value = pulse.At(0);
				pulse.Motion.Points[1].Value.Value = pulse.At(1);
			}
		}
		if (pulse.Shared)
			return age < Settled || age >= RivalWindow || !Superseded(wire, pulse.Slot, pulse.Material.TextureOffset.Value.x, pulse.UvSpan, shared: true);
		var offset = pulse.At(progress);
		pulse.Material.TextureOffset.Value = offset;
		return !Superseded(wire, pulse.Slot, offset.x, pulse.UvSpan, shared: false);
	}

	private static void Remove(State state, int index, double now) {
		var pulse = state.Pulses[index];
		state.Pulses[index] = state.Pulses[^1];
		state.Pulses.RemoveAt(state.Pulses.Count - 1);
		if (pulse.Shared) state.Networked--;
		if (state.LastStart.TryGetValue(pulse.Wire, out double last) && last == pulse.Start) state.LastStart.Remove(pulse.Wire);
		var slot = pulse.Slot;
		if (slot == null || slot.IsRemoved) return;
		if (state.Pulses.Count > 0 && state.Spare.Count < 32 && now - pulse.Start >= pulse.Duration + 0.1
			&& slot.World.Session == null && pulse.Reusable is { Intact: true } overlay && slot.Parent == pulse.Wire.Slot) {
			if (state.Parking == null || state.Parking.IsRemoved) {
				state.Parking = slot.World.RootSlot.AddLocalSlot("PFO_IdleWirePulses");
				state.Parking.ActiveSelf = false;
			}
			slot.SetParent(state.Parking, keepGlobalTransform: false);
			if (slot.Parent == state.Parking) {
				overlay.Renderer.Mesh.Target = null;
				state.Spare.Push(overlay);
				return;
			}
		}
		slot.Destroy();
	}

	private sealed class LocalOverlay {
		internal readonly Slot Slot;
		internal readonly MeshRenderer Renderer;
		internal readonly UnlitMaterial Material;
		private bool edited;

		internal LocalOverlay(Slot slot, MeshRenderer renderer, UnlitMaterial material) {
			(Slot, Renderer, Material) = (slot, renderer, material);
			// Only the parent, mesh and animated texture fields are rebound. Any other edit prevents reuse.
			Action<IChangeable> changed = _ => edited = true;
			Watch(slot, slot.ParentReference);
			Watch(renderer, renderer.Mesh, renderer.Materials);
			Watch(material, material.Texture, material.TextureScale, material.TextureOffset);
			void Watch(Worker worker, ISyncMember first, ISyncMember second = null, ISyncMember third = null) {
				for (int i = 0; i < worker.SyncMemberCount; i++) {
					var member = worker.GetSyncMember(i);
					// UnlitMaterial fills its private shader references on first render.
					if (worker == material && member is AssetRef<Shader>) continue;
					if (member != first && member != second && member != third) member.Changed += changed;
				}
			}
		}

		internal bool Intact => !edited && !Slot.IsRemoved && !Renderer.IsRemoved && !Material.IsRemoved
			&& Slot.ComponentCount == 2 && Slot.ChildrenCount + Slot.LocalChildrenCount == 0
			&& Renderer.Materials.Count == 1 && Renderer.Materials[0] == Material && !Renderer.Materials.GetElement(0).IsLinked
			&& Material.MaskTexture.Target == null
			&& !Linked(Slot) && !Linked(Renderer) && !Linked(Material);

		private static bool Linked(Worker worker) {
			for (int i = 0; i < worker.SyncMemberCount; i++)
				if (worker.GetSyncMember(i).IsLinked) return true;
			return false;
		}
	}

	private static LocalOverlay TakeSpare(State state, Slot wire) {
		while (state.Spare.TryPop(out var spare)) {
			var slot = spare.Slot;
			if (slot.IsRemoved || slot.Parent != state.Parking) continue;
			if (spare.Intact) {
				slot.SetParent(wire, keepGlobalTransform: false);
				if (slot.Parent == wire) return spare;
			}
			slot.Destroy();
		}
		return null;
	}

	private static void ClearSpare(State state) {
		if (state.Parking == null) return;
		if (!state.Parking.IsRemoved) state.Parking.Destroy();
		state.Parking = null;
		state.Spare.Clear();
	}

	// The strip and tube builders generate distance/width or distance/circumference UVs, not a normalized 0..1 range.
	private sealed class WirePath(WireMeshBase mesh) {
		internal readonly WireMeshBase Mesh = mesh;
		private int lastUpdate = -1;
		private float start, span;
		private bool valid;

		internal bool Read(int update, out float uvStart, out float uvSpan) {
			if (update != lastUpdate) {
				valid = WireAtlas.TryGetSpan(Mesh, out start, out span);
				lastUpdate = update;
			}
			uvStart = start;
			uvSpan = span;
			return valid;
		}
	}

	private const int MaximumPending = 4096;
	private const int MaximumActive = 1024;
	private const int MaximumNetworked = 64;
	private const double NetworkedPerSecond = 16;
	private const string SlotName = "PFO_WirePulse";
	private const string PulseTag = "ProtoFluxOverhaul.ImpulseVisualizer.Pulse";
	private const double RetargetInterval = 0.1;
	// Allow new slots to replicate before checking for competing publishers, then stop after the latency window.
	private const double RivalWindow = 1, Settled = 0.25;
	private static readonly ConditionalWeakTable<World, State> States = new();
	private static readonly ConditionalWeakTable<WireMeshBase, WirePath> Paths = new();

	private struct WireEntry {
		internal SlimList<ProtoFluxImpulseProxy> Proxies;
		internal int Pending;
		// Only the world thread schedules visuals. A loop can request
		// the same arrival thousands of times in a single batch.
		internal int Batch;
		internal double Start;
		internal ProtoFluxImpulseProxy Scheduled;
	}

	private sealed class WireSnapshot(int capacity = 0) {
		internal readonly Dictionary<(INode Source, IOperation Target), WireEntry> Wires = new(capacity);
		internal readonly HashSet<ProtoFluxNodeGroup> Groups = new();
		internal readonly Dictionary<ProtoFluxImpulseProxy, Slot> Receipts = new(capacity);
		internal Dictionary<ProtoFluxImpulseProxy, ProtoFluxNodeGroup> Unregistered;
		internal bool HasSharedWire;
		internal volatile bool Dirty;

		internal bool TryReceipt(ProtoFluxImpulseProxy proxy, WireSnapshot current, out Slot receipt) {
			if (Receipts.TryGetValue(proxy, out receipt)) return true;
			// Only a still-unchanged initial build can use a receipt issued in a later batch.
			return Unregistered != null && Unregistered.TryGetValue(proxy, out var group)
				&& group == proxy.Node.Target.Group && group.RebuildCount == 1 && current.Receipts.TryGetValue(proxy, out receipt);
		}

		// Once published, the table never resizes. Producers only touch Pending.
		// A tight For loop must leave room for LoopEnd and the next branch.
		internal bool Reserve(INode source, IOperation target) {
			ref var edge = ref CollectionsMarshal.GetValueRefOrNullRef(Wires, (source, target));
			return Unsafe.IsNullRef(ref edge) ? Dirty : TryReserve(ref edge.Pending, MaximumPerWire);
		}

		internal void Release(INode source, IOperation target) {
			ref var edge = ref CollectionsMarshal.GetValueRefOrNullRef(Wires, (source, target));
			if (!Unsafe.IsNullRef(ref edge)) Interlocked.Decrement(ref edge.Pending);
		}
	}

	private readonly record struct Request(INode Source, IOperation Target, bool Continuation, WirePulseJourney Journey,
		WireSnapshot AtSend, Slot StockReceipt, User Executor);

	private sealed class State {
		internal readonly HashSet<ProtoFluxImpulseProxy> Proxies = new();
		internal int CountAfterPrune;
		// Keep the last complete snapshot until its replacement is ready. Async producers can still
		// attach the exact receipt they saw, without retaining an extra generation of the graph.
		internal volatile WireSnapshot Snapshot = new();
		internal readonly ConcurrentQueue<Request> Pending = new();
		internal Dictionary<INode, Queue<Request>> Starting;
		internal int PendingCount;
		internal bool TryTake(out Request request) {
			while (Pending.TryDequeue(out request)) {
				if (Starting != null && Starting.TryGetValue(request.Source, out var waiting)) {
					waiting.Enqueue(request);
					continue;
				}
				Release(request);
				return true;
			}
			return false;
		}
		internal void Release(Request request) {
			request.AtSend.Release(request.Source, request.Target);
			Interlocked.Decrement(ref PendingCount);
		}
		internal int DrainQueued;
		internal int Batch;
		internal Action DrainAction;
		internal readonly PriorityQueue<(ProtoFluxImpulseProxy Proxy, ProtoFluxWireManager Wire, INode Source, IOperation Target, float Duration, Slot Receipt, User Executor), double> Delayed = new();
		private double paused;

		// After a long frame, resume at the next hop so overdue branches stay together without a burst.
		internal double PlaybackTime(double now) {
			double time = now - paused;
			if (!Delayed.TryPeek(out var next, out double start) || time - start < next.Duration) return time;
			paused += time - start;
			return start;
		}

		internal readonly Queue<ProtoFluxWireManager> Waiting = new();
		internal readonly Dictionary<ProtoFluxWireManager, (Slot Receiver, float Duration, bool Sequential, Slot Receipt, User Executor)> WaitingWires = new();
		internal readonly List<Pulse> Pulses = new();
		internal readonly Stack<LocalOverlay> Spare = new();
		internal Slot Parking;
		internal readonly Dictionary<ProtoFluxWireManager, double> LastStart = new();
		internal readonly WirePulseConnectorFlash Flashes = new();
		internal NativePulseObservations Observations;
		internal int Networked;
		internal double Tokens = MaximumNetworked, TokensTime;
		internal bool Ticking;
		internal LoadedTemplate Template;
		internal StaticTexture2D Texture;
		internal bool UsePictures;
		internal AssetLoader<ITexture2D> PeerLoader;
		internal bool ReportedFailure;
	}

	// Loaded and duplicated graphs can fire before Setup. Register first, then wait for meshes without replaying logic.
	internal static void PrepareLoaded(ProtoFluxNodeGroup group, HashSet<INode> authored) {
		var world = group.World;
		if (world.InputInterface.HeadOutputDevice == HeadOutputDevice.Headless) return;
		State state = null;
		var outputs = new List<ProtoFluxImpulseProxy>();
		foreach (var node in group.Nodes) {
			if (!authored.Contains(node.NodeInstance) || node.NodeImpulseCount + node.NodeImpulseListCount == 0 ||
				node.GetVisualSlot() is not { } visual) continue;
			outputs.Clear();
			visual.GetComponentsInChildren(outputs);
			foreach (var proxy in outputs) {
				if (proxy.Node.Target != node || proxy.Wire.Target?.ConnectPoint.Target == null) continue;
				state ??= States.GetOrCreateValue(world);
				if (state.Proxies.Add(proxy)) PulseOwnership.WatchReceipts(node);
			}
		}
		if (state == null) return;
		Invalidate(world, state);
		var waiting = new Queue<Request>();
		var starting = state.Starting ??= new();
		foreach (var source in authored) starting.TryAdd(source, waiting);
		// Limit the wait even if other groups keep loading in the same world.
		int expires = world.Time.LocalUpdateIndex + MaximumPending / AdoptionsPerRefresh;
		void Resume() {
			if (state.Starting != starting) return;
			if (state.Snapshot.Unregistered != null && world.Time.LocalUpdateIndex < expires) {
				world.RunInUpdates(1, Resume);
				return;
			}
			foreach (var source in authored)
				if (starting.GetValueOrDefault(source) == waiting) starting.Remove(source);
			if (starting.Count == 0) state.Starting = null;
			if (waiting.Count == 0) return;
			// Retain the original receipt and queue reservation through the normal drain.
			while (waiting.TryDequeue(out var request)) state.Pending.Enqueue(request);
			QueueDrain(world, state);
		}
		world.RunInUpdates(3, Resume);
	}

	internal static bool HasWires(World world, ProtoFluxNodeGroup group) {
		if (world == null || !States.TryGetValue(world, out var state)) return false;
		var snapshot = state.Snapshot;
		return snapshot.Dirty || snapshot.Groups.Contains(group);
	}

	internal static void Invalidate(World world) {
		if (States.TryGetValue(world, out var state)) Invalidate(world, state);
	}

	private static void Invalidate(World world, State state) {
		if (state.Snapshot.Dirty) return;
		state.Snapshot.Dirty = true;
		if (WirePulseTrace.Enabled) world.RunSynchronously(() => Refresh(world));
	}

	internal static void Refresh(World world) {
		if (!States.TryGetValue(world, out var state)) return;
		var snapshot = Refresh(world, state);
		if (WirePulseTrace.Enabled && world.Session != null) NativePulseObservations.Refresh(ref state.Observations, world, snapshot.Receipts);
		if (WirePulseTrace.Enabled && snapshot.Receipts.Count > 0) RefreshIndicator(world);
		if (!snapshot.HasSharedWire && state.Networked == 0) ReleasePeerLoader(state);
	}

	// Spread receipt creation for large loaded graphs over several updates.
	private const int AdoptionsPerRefresh = 64;

	private static WireSnapshot Refresh(World world, State state) {
		if (state.Snapshot is { Dirty: false } current) return current;
		Prune(state);
		using var routes = PulseOwnership.Routes.Borrow();
		var snapshot = new WireSnapshot(Math.Min(state.Proxies.Count, state.Snapshot.Receipts.Count));
		int adopted = 0;
		bool deferred = false;
		foreach (var proxy in state.Proxies) {
			var receipt = PulseOwnership.ResolveReceipt(proxy.Wire.Target, routes, adopted < AdoptionsPerRefresh, out bool created);
			if (created) adopted++;
			if (receipt == null) {
				if (adopted < AdoptionsPerRefresh) continue;
				deferred = true;
				if (state.Starting == null || proxy.Node.Target.NodeInstance is not { } source ||
					!state.Starting.ContainsKey(source) || proxy.Node.Target.Group is not { RebuildCount: 1 } group) continue;
				(snapshot.Unregistered ??= new()).Add(proxy, group);
			}
			if (proxy.NodeImpulse.Target?.Target is not INodeOperation { MappedOperation: { } operation }) continue;
			if (receipt != null) snapshot.Receipts.Add(proxy, receipt);
			var edge = (proxy.Node.Target.NodeInstance, operation);
			CollectionsMarshal.GetValueRefOrAddDefault(snapshot.Wires, edge, out _).Proxies.Add(proxy);
			snapshot.Groups.Add(proxy.Node.Target.Group);
			if (!proxy.Wire.Target.Slot.IsLocalElement) snapshot.HasSharedWire = true;
		}
		if (deferred) world.RunInUpdates(1, () => Invalidate(world));
		return state.Snapshot = snapshot;
	}

	private static void Prune(State state) {
		state.Proxies.RemoveWhere(static proxy => proxy.IsRemoved || proxy.Node.Target == null || proxy.Wire.Target == null);
		state.CountAfterPrune = state.Proxies.Count;
	}

	// Traced execution is local unless a display identifies a remote user. A stock report can have an unknown executor.
	internal static void Enqueue(World world, INode source, IOperation target, bool continuation, WirePulseJourney journey, User executor = null)
		=> EnqueueWithReceipt(world, source, target, continuation, journey, null, executor);

	internal static void EnqueueWithReceipt(World world, INode source, IOperation target, bool continuation, WirePulseJourney journey, Slot stockReceipt, User executor) {
		if (world.IsDisposed || world.IsDestroyed || !States.TryGetValue(world, out var state)) return;
		var snapshot = state.Snapshot;
		// Several senders can share a target. Reserve queue space only for visible edges.
		if (!snapshot.Reserve(source, target)) return;
		if (!TryReserve(ref state.PendingCount, MaximumPending)) {
			snapshot.Release(source, target);
			return;
		}
		if (stockReceipt == null) executor ??= world.LocalUser;
		state.Pending.Enqueue(new(source, target, continuation, journey, snapshot, stockReceipt, executor));
		QueueDrain(world, state);
	}

	// Busy loops usually find the budget full. Only race for a slot when one looks free.
	private static bool TryReserve(ref int count, int limit) {
		if (Volatile.Read(ref count) >= limit) return false;
		if (Interlocked.Increment(ref count) <= limit) return true;
		Interlocked.Decrement(ref count);
		return false;
	}

	private static void QueueDrain(World world, State state) {
		if (Interlocked.CompareExchange(ref state.DrainQueued, 1, 0) == 0)
			world.RunSynchronously(state.DrainAction ??= CreateDrainAction(world, state));
	}

	private static Action CreateDrainAction(World world, State state) => () => Drain(world, state);

	private static void Drain(World world, State state) {
		try {
			if (world.IsDisposed || world.IsDestroyed || !WirePulseTrace.Enabled) {
				ClearPending(state);
				return;
			}
			using var routes = PulseOwnership.Routes.Borrow();
			var snapshot = Refresh(world, state);
			var wires = snapshot.Wires;
			float duration = Duration(Config.GetValue(WIRE_PULSE_DURATION));
			double now = state.PlaybackTime(world.Time.WorldTime);
			int batch = ++state.Batch;
			for (int i = 0; i < MaximumPending && state.TryTake(out var request); i++) {
				ref var edge = ref CollectionsMarshal.GetValueRefOrNullRef(wires, (request.Source, request.Target));
				if (state.Pulses.Count >= MaximumActive || Unsafe.IsNullRef(ref edge)) continue;
				ProtoFluxImpulseProxy match = null;
				Slot matchedReceipt = null;
				foreach (var proxy in edge.Proxies) {
					if (!Matches(proxy, request.Source, request.Target)
						|| (proxy.ImpulseType.Value == ImpulseType.Continuation) != request.Continuation
						|| !request.AtSend.TryReceipt(proxy, snapshot, out var receipt)
						|| PulseOwnership.FindReceipt(proxy.Wire.Target, routes) != receipt) continue;
					if (match == null) {
						match = proxy;
						matchedReceipt = receipt;
						continue;
					}
					if (proxy.NodeImpulse.Target != match.NodeImpulse.Target) {
						match = null;
						break;
					}
					// Concurrent unpacking can duplicate visuals. All clients prefer the lowest visible wire ID.
					if (Drawn(proxy) && (!Drawn(match) || proxy.Wire.Target.ReferenceID.CompareTo(match.Wire.Target.ReferenceID) < 0)) {
						match = proxy;
						matchedReceipt = receipt;
					}
				}
				if (match == null) continue;
				if (request.StockReceipt != null ? request.StockReceipt != matchedReceipt :
					world.Session != null && StockPulseReports.IsPublishing(matchedReceipt)) continue;
				double start = request.Journey?.Schedule(request.Source, request.Target.OwnerNode, now, duration) ?? now;
				var wire = match.Wire.Target;
				if (start <= now) Spawn(world, state, wire, duration, request.Journey != null, request.Executor, matchedReceipt);
				else if (state.Delayed.Count < MaximumPending) {
					// Schedule before coalescing so downstream branches still receive their arrival times.
					if (edge.Batch == batch && edge.Scheduled == match && edge.Start == start) continue;
					edge.Batch = batch;
					edge.Scheduled = match;
					edge.Start = start;
					state.Delayed.Enqueue((match, wire, request.Source, request.Target, duration, matchedReceipt, request.Executor), start);
					EnsureTicking(world, state);
				}
			}
		} catch (Exception e) {
			ClearPending(state);
			Report(state, e);
		} finally {
			// A producer may have enqueued during the drain or just after its final TryDequeue.
			Interlocked.Exchange(ref state.DrainQueued, 0);
			if (!state.Pending.IsEmpty) QueueDrain(world, state);
		}
	}

	private static void Report(State state, Exception e) {
		if (state.ReportedFailure) return;
		state.ReportedFailure = true;
		Logger.Error("Wire pulse visualization failed", e);
	}

	private static bool Matches(ProtoFluxImpulseProxy proxy, INode source, IOperation target) =>
		!proxy.IsRemoved && proxy.Node.Target?.NodeInstance == source &&
		(proxy.NodeImpulse.Target?.Target as INodeOperation)?.MappedOperation == target;

	private static bool Drawn(ProtoFluxImpulseProxy proxy) => proxy.Wire.Target is { IsRemoved: false } wire && wire.ConnectPoint.Target != null;

	private static void ClearPending(State state) {
		if (state.Starting is { } starting) {
			state.Starting = null;
			foreach (var waiting in starting.Values)
				while (waiting.TryDequeue(out var request)) state.Release(request);
		}
		while (state.TryTake(out _)) { }
	}

	internal static void Clear(World world) {
		if (!States.TryGetValue(world, out var state)) return;
		if (!WirePulseTrace.Enabled) NativePulseObservations.Clear(ref state.Observations);
		ClearPending(state);
		Prune(state);
		state.Delayed.Clear();
		state.Waiting.Clear();
		state.WaitingWires.Clear();
		foreach (var pulse in state.Pulses) pulse.RemoveImage();
		state.Pulses.Clear();
		ClearSpare(state);
		state.LastStart.Clear();
		state.Networked = 0;
		if (!WirePulseTrace.Enabled) ReleasePeerLoader(state);
		state.Flashes.Clear();
	}

	// MaximumNetworked alone would let short durations recreate the whole networked set several times a second.
	private static bool CanPublish(State state, double now) {
		if (state.Networked >= MaximumNetworked) return false;
		state.Tokens = Math.Min(MaximumNetworked, state.Tokens + Math.Max(0, now - state.TokensTime) * NetworkedPerSecond);
		state.TokensTime = now;
		return state.Tokens >= 1;
	}

	// Shared pulses win over local ones. Prefer the wire owner, then the lowest allocation ID.
	private static bool Superseded(ProtoFluxWireManager wire, Slot own, float offset, float uvSpan, bool shared) {
		if (!shared && wire.World.Session == null) return false;
		byte mine = shared ? wire.LocalUser.AllocationID : default;
		// Slot.Children enumerates through an interface on current clients. This scan runs on every moving pulse.
		var slot = wire.Slot;
		for (int i = 0, count = slot.ChildrenCount; i < count; i++) {
			var other = slot[i];
			if (other.IsLocalElement || other == own) continue;
			byte theirs = other.ReferenceID.User;
			if ((shared && theirs == mine) || PublishedMaterial(other) is not { } material) continue;
			float distance = Math.Abs(material.TextureOffset.Value.x - offset);
			if (!float.IsFinite(distance) || distance >= Overlap(uvSpan)) continue;
			if (!shared) return true;
			byte owner = Permissions.WireOwner(wire).Slot.ReferenceID.User;
			if (theirs == owner || (mine != owner && theirs < mine)) return true;
		}
		return false;
	}

	// Older peers publish the same panner-driven material without a tag. Recognize it for overlap checks only.
	private static UnlitMaterial PublishedMaterial(Slot slot) {
		if (slot.Tag == PulseTag) return slot.GetComponent<UnlitMaterial>();
		if (slot.Name != SlotName || slot.PersistentSelf || slot.GetComponent<DestroyOnUserLeave>() == null) return null;
		var material = slot.GetComponent<UnlitMaterial>();
		return material != null && slot.GetComponent<Panner2D>()?.Target == material.TextureOffset ? material : null;
	}

	private static void EnsureTicking(World world, State state) {
		if (state.Ticking) return;
		state.Ticking = true;
		world.Coroutines.StartCoroutine(Animate(world, state));
	}

	// One loop per world animates every pulse, instead of a coroutine per pulse.
	private static IEnumerator<Context> Animate(World world, State state) {
		try {
			while (Tick(world, state)) yield return Context.WaitForNextUpdate();
		} finally {
			state.Ticking = false;
		}
	}

	private static bool Tick(World world, State state) {
		if (world.IsDisposed || world.IsDestroyed) return false;
		double now = world.Time.WorldTime;
		using var routes = PulseOwnership.Routes.Borrow();
		double playback = state.PlaybackTime(now);
		while (state.Delayed.TryPeek(out var delayed, out double start) && start <= playback) {
			state.Delayed.Dequeue();
			// The wire may have been reconnected or its graph rebuilt while the pulse waited.
			var proxy = delayed.Proxy;
			if (WirePulseTrace.Enabled && Matches(proxy, delayed.Source, delayed.Target) && proxy.Wire.Target == delayed.Wire
				&& PulseOwnership.FindReceipt(delayed.Wire, routes) == delayed.Receipt) {
				try {
					Spawn(world, state, delayed.Wire, delayed.Duration, true, delayed.Executor, delayed.Receipt);
				} catch (Exception e) {
					Report(state, e);
				}
			}
		}
		int update = world.Time.LocalUpdateIndex;
		for (int i = state.Pulses.Count - 1; i >= 0; i--)
			if (!Advance(state, state.Pulses[i], now, update, routes)) Remove(state, i, now);
		for (int i = 0; i < MaximumNetworked && state.Waiting.Count != 0 && state.Pulses.Count < MaximumActive && CanPublish(state, now); i++) {
			var wire = state.Waiting.Dequeue();
			state.WaitingWires.Remove(wire, out var pending);
			if (!WirePulseTrace.Enabled || wire.IsRemoved || pending.Receiver == null || pending.Receiver.IsRemoved
				|| wire.ConnectPoint.Target != pending.Receiver || PulseOwnership.FindReceipt(wire, routes) != pending.Receipt) continue;
			try { Spawn(world, state, wire, pending.Duration, pending.Sequential, pending.Executor, pending.Receipt, fromQueue: true); } catch (Exception e) { Report(state, e); }
		}
		state.Flashes.Update(now, state.Pulses.Count > 0);
		if (state.Pulses.Count == 0 || world.Session != null) ClearSpare(state);
		if (state.Networked == 0 && state.PeerLoader != null && state.Snapshot is { Dirty: false, HasSharedWire: false }) ReleasePeerLoader(state);
		return state.Pulses.Count > 0 || state.Delayed.Count > 0 || state.Waiting.Count > 0 || state.Flashes.Count > 0;
	}

	private static bool IsOverlay(Slot slot) {
		if (slot.PersistentSelf) return false;
		if (slot.Tag == PulseTag) return PulseOwnership.Receipt(slot.Parent?.GetComponent<ProtoFluxWireManager>()) != null
			&& slot.GetComponent<MeshRenderer>() != null && slot.GetComponent<UnlitMaterial>() != null;
		if (slot.Tag != WirePulseConnectorFlash.Tag) return DisplayTicks.OwnsRoot(slot);
		var host = slot.Parent;
		if (host == null || !WirePulseConnectorFlash.HasFade(slot) || !States.TryGetValue(slot.World, out var state)) return false;
		foreach (var proxy in state.Proxies) {
			if (proxy.IsRemoved || proxy.Wire.Target is not { IsRemoved: false } wire) continue;
			var receiver = wire.ConnectPoint.Target;
			if ((wire.Slot == host || receiver == host || WirePulseConnectorFlash.Connector(wire.Slot)?.Slot == host
				|| WirePulseConnectorFlash.Connector(receiver)?.Slot == host)
				&& PulseOwnership.Receipt(wire) != null) return true;
		}
		return false;
	}

	// Hook Setup directly. Generic specialization can bypass a patch on the proxy OnChanges method.
	[HarmonyPatch(typeof(ProtoFluxWireManager), nameof(ProtoFluxWireManager.Setup))]
	private static class RegisterPatch {
		private static void Postfix(ProtoFluxWireManager __instance) {
			try {
				// Skip clients using -Device Headless. Dedicated headless hosts never start the mod.
				if (__instance.World.InputInterface.HeadOutputDevice == HeadOutputDevice.Headless) return;
				var slot = __instance.Slot;
				for (int i = 0; i < 3 && slot != null; i++, slot = slot.Parent) {
					var proxy = slot.GetComponent<ProtoFluxImpulseProxy>();
					if (proxy == null || proxy.IsRemoved || proxy.Wire.Target != __instance) continue;
					if (!PulseOwnership.Candidate(proxy.Node.Target)) return;
					PulseOwnership.WatchReceipts(proxy.Node.Target);
					var world = proxy.World;
					var state = States.GetOrCreateValue(world);
					if (state.Proxies.Add(proxy) && state.Proxies.Count > Math.Max(64, state.CountAfterPrune * 2)) Prune(state);
					Invalidate(world, state);
					return;
				}
			} catch (Exception e) {
				Logger.Error("Failed to register an impulse wire", e);
			}
		}
	}

	// Copies get new IDs. Filter stale effects and receipts without mutating caller settings.
	[HarmonyPatch(typeof(Slot), nameof(Slot.Duplicate))]
	private static class DuplicatePatch {
		private static void Prefix(ref DuplicationSettings settings) {
			var callerFilter = settings?.SlotFilter;
			var callerComponents = settings?.ComponentFilter;
			settings = new DuplicationSettings {
				SlotFilter = callerFilter == null ? static slot => !Skipped(slot) : slot => callerFilter(slot) && !Skipped(slot),
				ComponentFilter = callerComponents == null ? static c => !PulseOwnership.IsRecord(c)
					: c => callerComponents(c) && !PulseOwnership.IsRecord(c),
				TypeRemapper = settings?.TypeRemapper,
				SlotMapping = settings?.SlotMapping
			};
		}

		private static bool Skipped(Slot slot) => IsOverlay(slot) || PulseOwnership.IsRecord(slot);
	}
}
