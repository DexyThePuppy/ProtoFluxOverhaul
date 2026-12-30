<h1 align="center">
  <img alt="ProtoFluxOverhaul" width="720" src="ProtoFluxOverhaul/Resources/Images/protoflux_overhaul_logo.svg">
</h1>

<p align="center"><em><strong>Wire</strong> your <strong>nodes</strong> in <strong>style</strong></em></p>

Customize your ProtoFlux nodes, wires and connectors in [Resonite](https://resonite.com/). Watch impulses travel along wires, highlight selected nodes in 3D and add your own sounds and particles. 🐾

| Vanilla | Overhaul Preset |
|:---:|:---:|
| [<img src="ProtoFluxOverhaul/Resources/Images/Example_Vanilla.png" alt="Vanilla ProtoFlux timer and addition graphs" width="420"/>](ProtoFluxOverhaul/Resources/Images/Example_Vanilla.png) | [<img src="ProtoFluxOverhaul/Resources/Images/Example_Template.png" alt="The same graphs with the Overhaul Preset and flat wires" width="420"/>](ProtoFluxOverhaul/Resources/Images/Example_Template.png) |

| Overhaul Connector | Overhaul Wire |
|:---:|:---:|
| [<img src="ProtoFluxOverhaul/Resources/Images/Node_Template.png" alt="Write node with the Overhaul Template and flat Overhaul Connector" width="400"/>](ProtoFluxOverhaul/Resources/Images/Node_Template.png) | [<img src="ProtoFluxOverhaul/Resources/Images/SmallPreview.png" alt="Flat Wire template showing scalar, 2D, 3D, 4D and flow wires" width="320"/>](ProtoFluxOverhaul/Resources/Images/SmallPreview.png) |

## 🐕 Installation

1. Install [ResoniteModLoader](https://github.com/resonite-modding-group/ResoniteModLoader/wiki/Installation) or [MonkeyLoader](https://github.com/ResoniteModdingGroup/MonkeyLoader.GamePacks.Resonite/releases/latest) with its RML compatibility bridge.
2. Copy **`ProtoFluxOverhaul.dll`** into `rml_mods` for all five features. For a smaller selection, copy only the modules you want from the table below.
3. Add [SpecialItemsLib](https://github.com/art0007i/SpecialItemsLib) to `rml_mods` for templates and presets.
4. Start Resonite and [choose a preset or individual templates](#presets-and-templates).

**Upgrading?** Replace your previous ProtoFluxOverhaul files. Use either the full DLL or individual modules from the same release. Keep your config.

| Module | What it adds |
|---|---|
| `ProtoFluxOverhaul_Nodes.dll` | Node templates, title hover and 3D selection outlines |
| `ProtoFluxOverhaul_Wires.dll` | Wire and connector templates, scrolling and connector sizing |
| `ProtoFluxOverhaul_ImpulseVisualizer.dll` | Traveling impulse indicators and connector flashes |
| `ProtoFluxOverhaul_Sounds.dll` | Sounds for wires, nodes and buttons |
| `ProtoFluxOverhaul_Particles.dll` | Particle effects for wires, nodes and impulses |

## Presets and templates

Paste this link into a Resonite world to get **Dexy's Dog Bowl**.

```text
resrec:///U-1NWSXyNbyjY/R-958A1B0DC56EFC0C426EED2C167BA5F347860858032B8994BA5C0DC45D30732A
```

Save the shortcut to your inventory, open it and go to **Dexys Mods&Resources → ProtoFluxOverhaul**.

**Use a preset** to apply a matching set of templates in one go. Open **Presets**, choose a look and press **Set ProtoFlux Template Preset**.

**Mix and match** by choosing your own favorites in **Templates**. An active preset overrides them, so press the preset button again to clear it first.

For example, open **Nodes**, select **Overhaul Template** and press **Set ProtoFlux Node Template**. Pick **Wire**, **Connectors**, **Sounds** and **Particles** the same way.

**Edit a node template** by spawning **Templates → Nodes → Overhaul Template** or another saved node template. Edit it with the Inspector, keep the node unpacked and save a copy to your inventory. Press **Set ProtoFlux Node Template** on your copy.

## 🎾 Configuration

Open **ProtoFluxOverhaul** in your mod settings. You can change these options while Resonite is running. Only installed modules appear.

### General

| Setting | Default | What it does |
|---|---|---|
| `Enabled` | `true` | Turns the mod on or off. Existing node visuals stay in place until rebuilt. |
| `Auto Rebuild Selected Nodes` | `false` | Rebuilds selected nodes with your templates. Skips nodes another modded user has customized or someone is handling. |
| `Verbose Permission Logging` | `false` | Logs ownership checks. |

**Auto Rebuild Selected Nodes** and **Verbose Permission Logging** appear when you install Nodes or Wires.

### Impulse Visualizer

| Setting | Default | What it does |
|---|---|---|
| `Wire Pulse Visuals` | `true` | Flashes connectors and shows traveling indicators when an image is available. |
| `Show Vanilla-Triggered Pulses on New PFO Wires` | `false` | Shows pulses when a host or player without the mod runs the logic. Leave room for three extra saved nodes per supported new connection. |
| `Sequential Wire Pulses` | `true` | Plays connected pulses in order without delaying execution. |
| `Wire Pulse Duration` | `2` | Sets the time to cross a wire, from 0.1 to 5 seconds. |
| `Wire Pulses Per Wire` | `8` | Limits simultaneous indicators on each wire, from 1 to 32. |
| `Wire Pulse Profile Picture` | `false` | Shows the picture of the user whose client ran the logic, when known. Automatic without a wire favorite. |

### Wires

| Setting | Default | What it does |
|---|---|---|
| `Connector Height` | `1` | Scales connectors from 0.25 to 1. Wire thickness follows the smaller end. |
| `Scroll Speed` | `[-0.5; 0]` | Sets texture speed along the X and Y axes. |
| `Scroll Repeat Interval` | `[1; 1]` | Sets how far the texture moves before it repeats. |

If wires stopped scrolling in an older headless world, equip the ProtoFlux Tool with the matching preset or wire template. Builders can restore scrolling on recognized wires this way. The mod skips wires in active use and leaves custom drivers alone.

### Nodes

| Setting | Default | What it does |
|---|---|---|
| `Node Type Colors` | `true` | Colors the category text and marked template elements by node type. The template controls the background. |
| `Type Name On Title Hover` | `true` | Shows the node’s type when you point at its title. Everyone in the session sees the change. |
| `Selection Outline` | `true` | Shows the Dev Tool’s animated 3D outline around the nodes you select, whoever owns them. Only you see the outline. |

### Sounds

Choose a preset with sounds or favorite a pack in **Templates → Sounds**. Actions without a clip stay silent.

| Setting | Default | What it does |
|---|---|---|
| `Wire Sounds` | `true` | Plays sounds when you grab, connect or cut a wire. |
| `Wire Drag Sounds` | `true` | Loops a sound as a wire changes length. Requires Wire Sounds. |
| `Node Sounds` | `true` | Plays sounds when you create, grab, release, delete or select nodes. |
| `Interface Sounds` | `true` | Plays sounds for node buttons and checkboxes. |
| `Others Hear Sounds` | `true` | Lets nearby users hear your sounds. |
| `Audio Volume` | `1` | Sets playback volume. |
| `Audio Min Distance` | `0.1` | Sets how far sound travels at full volume, in metres. |
| `Audio Max Distance` | `25` | Sets the distance in metres where the volume falloff ends. |

### Particles

| Setting | Default | What it does |
|---|---|---|
| `Particles` | `true` | Plays effects from your favorite particle pack for wires, nodes and impulses. Everyone in the session can see them. |

*Happy wiring!* 🐾
