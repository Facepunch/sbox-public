# Pips

The Pips overlay lets players select and edit nearby entities with the Select tool or by holding **C**. Hover a pip to see the entity's name. Select it to see its icon and controls.

## Connect a wire

Select a pip and hover a blue output on its right to reveal amber inputs on the left of other visible pips. The name appears above the pip, with toggles and other controls below it. Hold primary fire on the output, move to an input, and release to connect them. Releasing in empty space cancels the wire. Use Undo to remove the new connection, or right-click a pip and choose Unlink.

Right-click a blue output to disconnect all wires leaving it. Right-click an amber input to disconnect all wires feeding it. Selecting a pip shows its inputs so you can clear one directly.

Selecting a pip shows every wire feeding its inputs or leaving its outputs. Each connected pip shows its name and the socket at the other end of the wire. Distant pips appear too, and offscreen endpoints stay at the edge of the screen. Selecting several pips shows their combined connections.

Each wire curves out of a rim dot on its blue output and into the left edge of its amber input. Dashes travel from output to input. While you drag a new wire, the source pip stays visible even if you turn away.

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
