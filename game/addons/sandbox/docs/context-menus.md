# Object context menus

Put `[ContextMenu]` on a static method taking `ContextMenuBuilder` to add options when a player right-clicks an object in the Inspector. The method can be private and does not need a component attached to the scene.

```text
Right-click object
  -> find [ContextMenu] providers
  -> build options in Order
  -> remove empty submenus and redundant separators
  -> open the menu
  -> clicking an option runs its callback
```

## Add an action

This provider adds a reset-tint action to props. Return without adding anything when the target does not support your action.

```csharp
/// <summary>
/// Adds prop appearance actions to the Inspector.
/// </summary>
public static class PropAppearanceMenu
{
    /// <summary>
    /// Offers tint reset for props.
    /// </summary>
    [ContextMenu( Order = 180 )]
    private static void BuildMenu( ContextMenuBuilder menu )
    {
        var prop = menu.Target.GetComponent<Prop>();
        if ( !prop.IsValid() ) return;

        menu.AddOption( "Reset Tint", () => ResetTint( prop ), icon: "palette" );
    }

    /// <summary>
    /// Resets an accessible prop's tint and publishes the changed property.
    /// </summary>
    [Rpc.Host]
    private static void ResetTint( Prop prop )
    {
        if ( !prop.IsValid() || prop.IsProxy ) return;
        if ( !prop.GameObject.HasAccess( Rpc.Caller ) ) return;

        prop.Tint = Color.White;

        if ( prop.Network.Active )
        {
            prop.Network.Refresh();
        }
    }
}
```

Providers run locally and synchronously when the menu opens. Their signature must be `static void Method( ContextMenuBuilder menu )`. Lower `Order` values appear first; the default is zero. Declaring type and method name break ties. Options within one provider keep insertion order.

## Builder members

| Member | Purpose |
|---|---|
| `Target` | The clicked object's network root. |
| `Scene` | The target's scene, for looking up scene systems. |
| `AddOption( text, action, icon = null, enabled = true )` | Adds an action and returns its `Sandbox.UI.Menu` row. |
| `AddToggle( text, value, changed, icon = null, enabled = true )` | Adds a checkbox; `changed` receives the new bool value. Returns its row. |
| `AddSubmenu( text, icon = null )` | Returns another builder for immediate submenu construction. |
| `AddSeparator()` | Adds a separator between options. |

Text accepts literal labels or `#phrase` keys from the game's localization files. Empty submenus and leading, trailing or repeated separators are removed before opening.

## Add a toggle

The built-in prop provider uses the existing `GameManager.SetPropBreakable` host RPC:

```csharp
menu.AddToggle(
    "#spawnmenu.inspect.unbreakable",
    prop.Health <= 0,
    unbreakable => GameManager.SetPropBreakable( prop, !unbreakable ),
    icon: "shield"
).StaysOpen = false;
```

Toggles stay open by default; ordinary actions close the menu. Set `StaysOpen` on the returned row to change that. The Unbreakable checkbox closes so the next opening reflects the host's updated health and Break action.

Returned rows also expose `Checked` and `Enabled`. A preset can update several checkbox rows and enable or disable another action. Setting `Checked` changes the display without invoking the toggle callback.

## Build a submenu

Inside the reset-tint provider, replace the `AddOption` call with:

```csharp
var appearance = menu.AddSubmenu( "Appearance", icon: "palette" );
appearance.AddOption( "Reset Tint", () => ResetTint( prop ) );
```

Build the submenu immediately with the returned builder.

## Lifetime and authority

`ContextMenuBuilder` is a ref struct. Do not store it or capture it in a callback. Copy the target or component into a local and capture that instead. Providers build the menu synchronously; actions execute later, when the player clicks.

Callbacks added through the builder ignore deleted targets. They must still check captured components, permissions and current state in their host RPC. A disabled row is only a UI state; it does not authorize or protect a network operation. The attribute does not automatically turn callbacks into RPCs.

An invalid provider signature is logged and skipped. If a provider throws while building, its appended options are discarded and the remaining providers still run. Keep providers additive: configure your own returned rows rather than modifying other providers' entries.

Signal linking and disconnection use [pips](pips.md), not object context menus.
