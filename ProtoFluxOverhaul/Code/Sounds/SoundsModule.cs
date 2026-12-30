using System.Diagnostics;

using FrooxEngine.UIX;

using SkyFrost.Base;

namespace ProtoFluxOverhaul;

public sealed class SoundsModule : IPfoModule {
	public PfoFeatures Feature => PfoFeatures.Sounds;

	public void Initialize() {
		ModulePatches.PatchEach(this);
		ToolFeedback.PlaySound = InteractionSounds.Play;
		FavoriteTemplates.OnChange(TemplateKind.Sounds, InteractionSounds.Preload);
	}

	// Holding secondary on a node selects its group, or deselects the group if it was selected.
	[HarmonyPatch(typeof(ProtoFluxTool), nameof(ProtoFluxTool.OnSecondaryHold))]
	private static class SelectPatch {
		private static void Prefix(SyncRefList<ProtoFluxNodeVisual> ____selectedNodes, out int __state) {
			__state = ____selectedNodes.Count;
			// Clear a count left over from an earlier selection.
			SelectionRebuild.TakeRemoved();
		}

		private static void Postfix(ProtoFluxTool __instance, SyncRefList<ProtoFluxNodeVisual> ____selectedNodes, int __state) {
			try {
				// Auto Rebuild takes the nodes it rebuilds out of the selection for a moment. They still count as selected.
				int count = ____selectedNodes.Count + SelectionRebuild.TakeRemoved();
				if (count == __state || !Permissions.IsLocalTool(__instance)) return;
				InteractionSounds.Play(__instance.Slot, count > __state ? "NodeSelect" : "SelectionClear");
			} catch (Exception e) {
				Logger.Error("Failed to play the selection sound", e);
			}
		}
	}

	// Clear Selection in the context menu. A tool being removed calls this with clearList false to drop its highlights.
	[HarmonyPatch(typeof(ProtoFluxTool), "ClearSelection")]
	private static class ClearSelectionPatch {
		private static void Prefix(ProtoFluxTool __instance, SyncRefList<ProtoFluxNodeVisual> ____selectedNodes, bool clearList) {
			try {
				if (clearList && ____selectedNodes.Count > 0 && Permissions.IsLocalTool(__instance))
					InteractionSounds.Play(__instance.Slot, "SelectionClear");
			} catch (Exception e) {
				Logger.Error("Failed to play the selection clear sound", e);
			}
		}
	}

	// Buttons and check boxes on a node, such as a list's + and -, a call button or a field. A button's events only
	// run on the client of the user pointing at it, so no other client plays the sound too.
	[HarmonyPatch(typeof(Button), "RunHoverEnter")]
	private static class ButtonHoverPatch {
		private static void Postfix(Button __instance, ButtonEventData eventData) => PlayInterface(__instance, eventData, "ButtonHover");
	}

	[HarmonyPatch(typeof(Button), "RunPressed")]
	private static class ButtonPressPatch {
		private static void Postfix(Button __instance, ButtonEventData eventData) => PlayInterface(__instance, eventData, "ButtonPress");
	}

	private static void PlayInterface(Button button, ButtonEventData eventData, string role) {
		try {
			if (!InteractionSounds.IsEnabled(role) || eventData.source is not { IsUnderLocalUser: true }) return;
			if (button.Slot.GetComponentInParents<ProtoFluxNodeVisual>() == null) return;
			// A check box has taken its new state by now.
			if (role == "ButtonPress" && button.Slot.GetComponent<Checkbox>() is { } box) role = box.IsChecked ? "CheckboxOn" : "CheckboxOff";
			InteractionSounds.Play(button.Slot, role, eventData.globalPoint);
		} catch (Exception e) {
			Logger.Error("Failed to play the " + role + " sound", e);
		}
	}

	// A node's Grabbable shares the slot with its ProtoFluxNode. IsGrabbed can already be true when a
	// new grab is rejected, so only the returned grabbable confirms this grab.
	[HarmonyPatch(typeof(Grabbable), nameof(Grabbable.Grab))]
	private static class NodeGrabPatch {
		private static void Postfix(Grabbable __instance, Grabber grabber, bool supressEvents, IGrabbable __result) {
			try {
				if (supressEvents || __result != __instance || !grabber.IsUnderLocalUser) return;
				if (__instance.Slot.GetComponent<ProtoFluxNode>() != null)
					InteractionSounds.Play(__instance.Slot, "NodeGrab");
			} catch (Exception e) {
				Logger.Error("Failed to play the node grab sound", e);
			}
		}
	}

	// Deleting a held node releases it first, and so does taking it with the other hand. Neither should sound like a
	// release, so check after the current world action that the node still exists and no hand holds it.
	[HarmonyPatch(typeof(Grabbable), nameof(Grabbable.Release))]
	private static class NodeReleasePatch {
		private static void Prefix(Grabbable __instance, Grabber grabber, out bool __state) => __state = __instance.Grabber == grabber;

		private static void Postfix(Grabbable __instance, Grabber grabber, bool supressEvents, bool __state) {
			try {
				if (!__state || supressEvents || !grabber.IsUnderLocalUser || !InteractionSounds.IsEnabled("NodeRelease")) return;
				if (__instance.Slot.GetComponent<ProtoFluxNode>() == null) return;
				__instance.World.RunSynchronously(() => {
					if (!__instance.IsGrabbed)
						InteractionSounds.Play(__instance.Slot, "NodeRelease");
				}, updatable: __instance);
			} catch (Exception e) {
				Logger.Error("Failed to schedule the node release sound", e);
			}
		}
	}
}

// Shared sounds use a temporary player and a preloaded clip under __TEMP. Private and unshareable clips
// stay local.
internal static class InteractionSounds {
	private const double ReadyTimeoutSeconds = 15;

	private sealed class Sound {
		internal int LastPlayed = -1;
		internal int LastPick = -1;
	}

	private static readonly ConditionalWeakTable<List<IAssetProvider<AudioClip>>, Sound> Sounds = new();
	private static readonly ConditionalWeakTable<LoadedTemplate, Dictionary<Uri, StaticAudioClip>> Shared = new();

	internal static bool IsEnabled(string role) {
		if (!Config.GetValue(ENABLED)) return false;
		return role switch {
			"NodeCreate" or "NodeGrab" or "NodeRelease" or "NodeDelete" or "NodeSelect" or "SelectionClear" => Config.GetValue(NODE_SOUNDS),
			"ButtonHover" or "ButtonPress" or "CheckboxOn" or "CheckboxOff" => Config.GetValue(INTERFACE_SOUNDS),
			"WireDrag" => Config.GetValue(WIRE_SOUNDS) && Config.GetValue(WIRE_DRAG_SOUNDS),
			_ => Config.GetValue(WIRE_SOUNDS)
		};
	}

	internal static void Preload(World world) {
		if (FavoriteTemplates.Get(world, TemplateKind.Sounds) is not { } pack) return;
		if (!SharedAssets.InOwnBlock(world, "preloading sounds")) {
			world.RunSynchronously(() => Preload(world));
			return;
		}
		foreach (string role in pack.SoundNames) {
			if (!IsEnabled(role)) continue;
			var clips = pack.Sounds(role);
			Prepare(pack, clips);
			foreach (var clip in clips) Share(pack, clip);
		}
	}

	// Loaders belong to this favorite. Dropping it releases even the roles missing from the next pack.
	private static Sound Prepare(LoadedTemplate pack, List<IAssetProvider<AudioClip>> clips) {
		if (Sounds.TryGetValue(clips, out var sound)) return sound;
		foreach (var clip in clips) pack.Assets.AttachComponent<AssetLoader<AudioClip>>().Asset.Target = clip;
		return Sounds.GetOrCreateValue(clips);
	}

	internal static void Play(Slot at, string role, float3? position = null) {
		if (!IsEnabled(role)) return;
		var world = at.World;
		if (FavoriteTemplates.Get(world, TemplateKind.Sounds) is not { } pack || pack.Sounds(role) is not { } clips) return;
		if (!SharedAssets.InOwnBlock(world, "playing a sound")) {
			world.RunSynchronously(() => {
				if (!at.IsRemoved && !pack.Holder.IsRemoved) Play(at, role, position);
			});
			return;
		}
		// Grabbing a selection grabs every selected node in the same update.
		var sound = Prepare(pack, clips);
		int update = world.Time.LocalUpdateIndex;
		if (sound.LastPlayed == update) return;
		sound.LastPlayed = update;
		var player = CreatePlayer(pack, clips, sound, "OneShotAudio", out var output);
		if (player == null) return;
		player.Slot.GlobalPosition = position ?? at.GlobalPosition;
		world.Coroutines.StartTask(() => StartWhenReady(pack, role, player, output));
	}

	internal static AudioClipPlayer AddPlayer(LoadedTemplate pack, string role, string name, out AudioOutput output) {
		output = null;
		if (pack.Sounds(role) is not { } clips || !SharedAssets.InOwnBlock(pack.Holder.World, "wire drag audio")) return null;
		return CreatePlayer(pack, clips, Prepare(pack, clips), name, out output);
	}

	private static AudioClipPlayer CreatePlayer(LoadedTemplate pack, List<IAssetProvider<AudioClip>> clips, Sound sound, string name, out AudioOutput output) {
		output = null;
		int pick = 0;
		if (clips.Count > 1) {
			bool excludeLast = sound.LastPick >= 0;
			pick = RandomX.Range(0, clips.Count - (excludeLast ? 1 : 0));
			if (excludeLast && pick >= sound.LastPick) pick++;
		}
		sound.LastPick = pick;
		var clip = clips[pick];
		if (clip.IsRemoved) return null;
		var shared = Share(pack, clip);
		var slot = shared != null ? pack.SharedSlot().AddSlot(name, false) : pack.Assets.AddLocalSlot(name);
		if (shared != null) slot.DestroyWhenUserLeaves(slot.World.LocalUser);
		var player = slot.AttachComponent<AudioClipPlayer>();
		player.Clip.Target = shared ?? clip;
		output = slot.AttachComponent<AudioOutput>();
		output.Source.Target = player;
		output.Volume.Value = Config.GetValue(AUDIO_VOLUME);
		output.MinDistance.Value = Config.GetValue(AUDIO_MIN_DISTANCE);
		output.MaxDistance.Value = Config.GetValue(AUDIO_MAX_DISTANCE);
		return player;
	}

	// IsRegistered only means the native output exists. Also wait until the audio renderer
	// has integrated the change batch that set it up.
	internal static bool IsReady(AudioClipPlayer player, AudioOutput output, DateTime since) =>
		player.ClipLength > 0 && output.IsRegistered && player.Audio.Space.LatestIntegratedChangeTimestamp > since;

	// Preload shared clips before a short sound can expire. A local:// URL needs its originating machine in
	// the session.
	private static IAssetProvider<AudioClip> Share(LoadedTemplate pack, IAssetProvider<AudioClip> clip) {
		var world = pack.Holder.World;
		if (!Config.GetValue(OTHERS_HEAR_SOUNDS) || clip is not StaticAudioClip { URL.Value: { IsAbsoluteUri: true } url }) return null;
		if (!world.Engine.AssetManager.IsSupportedScheme(url)) url = url.MigrateLegacyURL(world.Engine.Cloud.Platform);
		if (!SharedAssets.CanShare(world, url)) return null;
		var shared = Shared.GetOrCreateValue(pack);
		if (shared.TryGetValue(url, out var known) && !known.IsRemoved) return known;
		var folder = pack.SharedSlot();
		known = folder.AttachComponent<StaticAudioClip>();
		known.URL.Value = url;
		folder.AttachComponent<AssetLoader<AudioClip>>().Asset.Target = known;
		return shared[url] = known;
	}

	// PlayOneShot can finish before the output is ready. Start the player and its cleaner together once the
	// clip and native output are ready.
	private static async Task StartWhenReady(LoadedTemplate pack, string role, AudioClipPlayer player, AudioOutput output) {
		var world = player.World;
		long started = Stopwatch.GetTimestamp();
		var since = DateTime.UtcNow;
		// If the clip was loaded before it was assigned, the player already has its length. If it loads later,
		// AudioClipPlayer.OnChanges needs one more update to pick it up, so wait until it's ready two updates in a row.
		bool readyBefore = false, loaded = player.ClipLength > 0;
		try {
			while (!world.IsDestroyed && !pack.Holder.IsRemoved && !player.IsRemoved && !output.IsRemoved && IsEnabled(role)) {
				bool ready = IsReady(player, output, since);
				if (ready && (readyBefore || loaded)) {
					var cleaner = player.Slot.AttachComponent<StoppedPlayableCleaner>();
					cleaner.Playable.Target = player;
					cleaner.GracePeriod.Value = 0.5f;
					player.Play();
					return;
				}
				if (Stopwatch.GetElapsedTime(started).TotalSeconds > ReadyTimeoutSeconds) {
					Logger.Warn($"Timed out loading the {role} sound.");
					break;
				}
				readyBefore = ready;
				await new NextUpdate();
			}
		} catch (Exception e) {
			Logger.Error("Failed to play the " + role + " sound", e);
		}
		if (!world.IsDestroyed && !player.IsRemoved) player.Slot.Destroy();
	}
}

// A loop that plays while a wire is dragged. Its speed follows how fast the wire gets longer or shorter.
internal static class WireDragSound {
	// Meters per second at user scale. StartRate is above StopRate so a slow drag doesn't toggle the loop every frame.
	private const float StartRate = 0.02f;
	private const float StopRate = 0.01f;
	private const float RateForMaximum = 0.5f;
	private const float MinimumSpeed = 0.5f;
	private const float MaximumSpeed = 2f;
	private const float SmoothingSeconds = 0.08f;
	// Seconds between speed changes on a loop others hear. Each is a network message, and the sweep still sounds smooth.
	private const double SpeedInterval = 0.05;
	private static readonly ConditionalWeakTable<ProtoFluxTool, DragState> States = new();

	private sealed class DragState {
		internal Slot Wire, Pack;
		internal AudioClipPlayer Player;
		internal AudioOutput Output;
		internal DateTime OutputAdded;
		internal float Length;
		internal double SpeedSent;
	}

	private static void Start(ProtoFluxTool tool, Slot wire, Slot point, float length) {
		if (FavoriteTemplates.Get(tool.World, TemplateKind.Sounds) is not { } pack) return;
		var player = InteractionSounds.AddPlayer(pack, "WireDrag", "WireDragAudio", out var output);
		if (player == null) return;
		player.Loop = true;
		output.DopplerLevel.Value = 0f;
		// A loop others hear is parented to the wire's end point, which the tool already moves on every client.
		var slot = player.Slot;
		if (!slot.IsLocalElement) {
			slot.SetParent(point, false);
			slot.LocalPosition = float3.Zero;
			slot.GlobalScale = float3.One;
		}
		States.Add(tool, new DragState {
			Wire = wire,
			Pack = pack.Holder,
			Player = player,
			Output = output,
			OutputAdded = DateTime.UtcNow,
			Length = length
		});
	}

	private static void Stop(ProtoFluxTool tool) {
		try {
			if (States.Remove(tool, out var state) && !state.Player.Slot.IsRemoved) state.Player.Slot.Destroy();
		} catch (Exception e) {
			Logger.Error("Failed to stop the wire drag sound", e);
		}
	}

	private static void Update(ProtoFluxTool tool, DragState state, Slot wire) {
		var point = tool.WirePoint.Target;
		if (point == null || (state != null && (state.Wire != wire || state.Pack.IsRemoved || state.Player.Slot.IsRemoved || !InteractionSounds.IsEnabled("WireDrag")))) {
			Stop(tool);
			return;
		}
		var position = point.GlobalPosition;
		float length = (position - wire.GlobalPosition).Magnitude;
		if (state == null) {
			Start(tool, wire, point, length);
			return;
		}

		var player = state.Player;
		bool local = player.Slot.IsLocalElement;
		if (local) player.Slot.GlobalPosition = position;
		// Low-pass the length rather than the rate: zero-mean hand tracking jitter cancels out,
		// while pulling or pushing the wire adds up. A long stalled frame is discarded.
		float rate = 0f;
		float delta = tool.Time.RawDelta;
		if (delta > 0f && delta <= 0.25f) {
			float filtered = state.Length + ((length - state.Length) * (1f - MathF.Exp(-delta / SmoothingSeconds)));
			float userScale = MathF.Max(0.0001f, MathF.Abs(tool.LocalUserRoot?.GlobalScale ?? 1f));
			rate = MathF.Abs(filtered - state.Length) / delta / userScale;
			state.Length = filtered;
		} else {
			state.Length = length;
		}

		if (rate > (player.IsPlaying ? StopRate : StartRate) && InteractionSounds.IsReady(player, state.Output, state.OutputAdded)) {
			// The square root lifts slow drags into an audible range and levels off toward MaximumSpeed.
			float response = MathF.Sqrt(MathF.Min((rate - StopRate) / (RateForMaximum - StopRate), 1f));
			double now = tool.Time.WorldTime;
			if (local || !player.IsPlaying || now - state.SpeedSent >= SpeedInterval) {
				player.Speed = MinimumSpeed + ((MaximumSpeed - MinimumSpeed) * response);
				state.SpeedSent = now;
			}
			if (!player.IsPlaying) player.Resume();
		} else if (player.IsPlaying) {
			// Pause rather than slow to zero, which would keep repeating one sample. The playhead
			// stays put, so the loop resumes where it stopped.
			player.Pause();
		}
	}

	[HarmonyPatch(typeof(ProtoFluxTool), "OnCommonUpdate")]
	private static class UpdatePatch {
		// Runs after vanilla has moved the desktop WirePoint for this frame. Other users' drags
		// replicate the temp wire too, so check for a local drag before doing anything else.
		private static void Postfix(ProtoFluxTool __instance, SyncRef<Slot> ____currentTempWire) {
			var wire = ____currentTempWire.Target;
			if (!States.TryGetValue(__instance, out var state)
				&& (wire == null || !InteractionSounds.IsEnabled("WireDrag") || !Permissions.IsLocalTool(__instance))) return;
			try {
				Update(__instance, state, wire);
			} catch (Exception e) {
				Stop(__instance);
				Logger.Error("Failed to update the wire drag sound", e);
			}
		}
	}

	[HarmonyPatch(typeof(ProtoFluxTool), "CleanupDraggedWire")]
	private static class CleanupPatch {
		private static void Prefix(ProtoFluxTool __instance) => Stop(__instance);
	}

	[HarmonyPatch(typeof(ProtoFluxTool), "OnDestroy")]
	private static class DestroyPatch {
		private static void Prefix(ProtoFluxTool __instance) => Stop(__instance);
	}
}
