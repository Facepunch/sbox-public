# Pips

The Pips overlay lets players select and edit nearby entities with the Select tool or by holding **C**. Hover a pip and its name fades in. Select it and the pip expands to show its icon while its controls and wires fade in.

## Choose who controls an input

Click the icon beside a key in the Inspector. **Creator** lets the player who spawned or pasted the object control it from anywhere. **Driver** uses the first occupied seat on the contraption. Each input has its own setting. A dash means the selected objects use different sources.

## Connect a wire

Select a pip and hover an output on its right to reveal inputs on the left of other visible pips. The name appears above the pip, with toggles and other controls below it. Hold primary fire on the output, move to an input, and release to connect them. Releasing in empty space cancels the wire. Use Undo to remove the new connection.

Right-click an output to disconnect all wires leaving it. Right-click an input to disconnect all wires feeding it. Selecting a pip shows its inputs so you can clear one directly.

Each pip's inputs share a left edge. They follow their declared order from top to bottom. Within the same order, default inputs come first, then inputs are sorted by display name.

Selecting a pip shows every wire feeding its inputs or leaving its outputs. Each connected pip shows its name and the socket at the other end of the wire. Distant pips appear too, and offscreen endpoints stay at the edge of the screen. Selecting several pips shows their combined connections.

Sockets and wires share the same blue. Each wire curves out of a dot on the output arrow and into the flat left edge of the input arrow. Dashes travel from output to input. While you drag a new wire, the source pip stays visible even if you turn away.

The white glyph shows what a socket sends or reads. A bolt means a one-shot pulse, a step means on/off and a wave means a number. A component reference has a plain socket. For example, the button’s **Pressed** output and the bulb’s **Trigger** input both show a step. **Turn On** shows a bolt.

Use `[SignalOutput]` for a pulse, `[SignalOutput.Bool]` for an on/off state and `[SignalOutput.Analog]` for a number. Plain `[SignalInput]` methods and properties get their glyph from their signature. Use `[SignalInput.Bool]` or `[SignalInput.Analog]` on a `SignalEvent` handler to identify the value it uses.

## Add a MidPip to a signal wire

Click a white dot on a signal wire and choose a MidPip from the list. The new MidPip is selected immediately, with an insertion dot on either side. Click an existing MidPip to select it, or right-click it to remove it. MidPips run in order from the output to the input.

**Delay** holds each event for 0 to 60 seconds, with a default of one second. **Invert** flips on and off, swaps press and release, and sends `1 - value` for analog signals. Component references connect directly and have no insertion dots.

Adding Delay shows its **Seconds** control immediately. Drag left or right to adjust the delay in tenths of a second. The number and teal fill follow the drag. Hold Shift for finer movement and release to apply. Invert has no settings, so clicking it just selects it on the wire.

Editing a wire’s MidPips replaces its pending signals with the source’s current state under the new settings.

Selection is local to each player. Adding, editing, or removing a MidPip updates the wire for everyone. A dupe preserves the MidPips, their order, and their settings. Spawning the dupe connects its copied endpoints.

To add a MidPip type, derive from `MidPip` and implement `Process`. Set its menu name and icon with `[Title]` and `[Icon]`. The MidPip inspector shows its `[Property]` settings. Editable float properties also appear on the wire. Add `[Range]` for a background fill and `[Step]` to set the increment.

On a component that provides a signal output, mark the `SignalOutput` property with `[Property, Sync( SyncFlags.FromHost )]` so its connections and MidPips are saved and replicated.

## Show a pip on an entity

Selectable physics props get a pip automatically when they're closer than 500 units. To give an entity without a collider its own pip, implement `IPip` and register the component while it's enabled.

```csharp
/// <summary>
/// Marks a camera position players can select in the world.
/// </summary>
public sealed class CameraPoint : Component, IPip
{
    protected override void OnEnabled() => PipRegistry.Register( this );
    protected override void OnDisabled() => PipRegistry.Unregister( this );
}
```

## Add a bool toggle

Put `[Pip.Toggle]` on a component's public bool property with a public getter and setter. When the entity is selected, the overlay shows a switch connected to its pip. Clicking the switch flips the value on the host.

```csharp
/// <summary>
/// Reverses the wheel's drive direction.
/// </summary>
[Pip.Toggle]
public bool Reversed { get; set; }
```

## Set the pip color and icon

Put `[Pip]` on the component class to choose its category. Use `[Icon]` for the selected icon. For example, the wheel declares both on the same line.

```csharp
[Pip( PipCategory.Motion ), Icon( "tire_repair" )]
```

| Category | Pip color | Example |
| --- | --- | --- |
| `Prop` (default) | White | Crate |
| `Motion` | Green | Wheel |
| `Control` | Amber | Button |
| `Device` | Blue | Camera |
