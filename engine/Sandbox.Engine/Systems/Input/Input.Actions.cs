using NativeEngine;
using Sandbox.Engine;

namespace Sandbox;

public static partial class Input
{
	/// <summary>
	/// Was the last button pressed a game controller button?
	/// </summary>
	public static bool UsingController { get; internal set; } = false;

	internal static ulong Actions
	{
		get => CurrentPlayerScope switch
		{
			0 => CurrentContext.ActionsCurrent,
			> 0 => CurrentController?.InputContext?.ActionsCurrent ?? 0,
			_ => CurrentContext.ActionsCurrent | (Controller.First?.InputContext?.ActionsCurrent ?? 0)
		};
		set => CurrentContext.ActionsCurrent = value;
	}

	static ulong LastActions
	{
		get => CurrentPlayerScope switch
		{
			0 => CurrentContext.ActionsPrevious,
			> 0 => CurrentController?.InputContext?.ActionsPrevious ?? 0,
			_ => CurrentContext.ActionsPrevious | (Controller.First?.InputContext?.ActionsPrevious ?? 0)
		};
		set => CurrentContext.ActionsPrevious = value;
	}

	/// <summary>
	/// Missing action names that we've warned about already.
	/// This gets cleared when actions are initialized again.
	/// </summary>
	private static HashSet<string> MissingActions { get; } = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// We pack actions bit-by-bit in CUserCmd, using the index (which is shared between realms) to map it to an action.
	/// This is an accessor to grab that index easily from its action.
	/// </summary>
	/// <param name="actionName"></param>
	/// <returns></returns>
	internal static int GetActionIndex( string actionName )
	{
		// Plain loop: a FindIndex lambda would capture actionName and allocate on every Down/Pressed/Released
		var actions = InputActions;
		if ( actions is null ) return -1;

		for ( int i = 0; i < actions.Count; i++ )
		{
			if ( string.Equals( actions[i].Name, actionName, StringComparison.OrdinalIgnoreCase ) )
				return i;
		}

		return -1;
	}

	/// <inheritdoc cref="GetActionIndex(string)"/>
	internal static int GetActionIndex( InputAction action )
	{
		return InputActions?.IndexOf( action ) ?? -1;
	}

	/// <summary>
	/// <see cref="GetActionIndex(string)"/>, warning once per missing action name.
	/// </summary>
	static int GetActionIndexOrWarn( string action )
	{
		var index = GetActionIndex( action );
		if ( index == -1 && !string.IsNullOrWhiteSpace( action ) && MissingActions.Add( action ) )
			Log.Warning( $"Couldn't find Input Action called \"{action}\"" );

		return index;
	}

	/// <summary>
	/// True if escape was pressed
	/// </summary>
	public static bool EscapePressed
	{
		get => InputRouter.EscapeWasPressed;
		set => InputRouter.EscapeWasPressed = value;
	}

	/// <summary>
	/// Action is currently pressed down
	/// </summary>
	[ActionGraphNode( "input.down" ), Pure, Category( "Input" ), Icon( "gamepad" )]
	public static bool Down( [InputAction] string action, bool complainOnMissing = true )
	{
		if ( Application.IsHeadless ) return false;
		if ( Suppressed ) return false;
		if ( string.IsNullOrWhiteSpace( action ) ) return false;

		var index = GetActionIndex( action );
		if ( index == -1 )
		{
			if ( complainOnMissing && MissingActions.Add( action ) )
				Log.Warning( $"Couldn't find Input Action called \"{action}\"" );

			return false;
		}

		return (Actions & 1UL << index) != 0;
	}

	internal static bool WasDownLastCommand( string action )
	{
		if ( Suppressed ) return false;
		if ( string.IsNullOrWhiteSpace( action ) ) return false;

		var index = GetActionIndexOrWarn( action );
		if ( index == -1 ) return false;

		return (LastActions & (1UL << index)) != 0;
	}

	/// <summary>
	/// Action wasn't pressed but now it is
	/// </summary>
	[ActionGraphNode( "input.pressed" ), Pure, Category( "Input" ), Icon( "gamepad" )]
	public static bool Pressed( [InputAction] string action )
	{
		if ( Application.IsHeadless ) return false;
		if ( Suppressed ) return false;
		return !WasDownLastCommand( action ) && Down( action );
	}

	/// <summary>
	/// Action was pressed but now it isn't
	/// </summary>
	[ActionGraphNode( "input.released" ), Pure, Category( "Input" ), Icon( "gamepad" )]
	public static bool Released( [InputAction] string action )
	{
		if ( Application.IsHeadless ) return false;
		if ( Suppressed ) return false;
		return WasDownLastCommand( action ) && !Down( action );
	}

	/// <inheritdoc cref="SetAction(int, bool)"/>
	internal static void SetAction( InputAction action, bool down ) => SetAction( GetActionIndex( action ), down );

	/// <inheritdoc cref="SetAction(int, bool)"/>
	public static void SetAction( string action, bool down ) => SetAction( GetActionIndexOrWarn( action ), down );

	/// <inheritdoc cref="SetLastAction(int, bool)"/>
	public static void SetLastAction( string action, bool down ) => SetLastAction( GetActionIndexOrWarn( action ), down );

	/// <summary>
	/// Remove this action, so it's no longer being pressed.
	/// </summary>
	/// <param name="action"></param>
	public static void Clear( string action )
	{
		var index = GetActionIndexOrWarn( action );
		if ( index == -1 ) return;

		SetAction( index, false );
		NetworkContext.PendingNetworkActions &= ~(1UL << index);
	}

	/// <summary>
	/// Clears the current input actions, so that none of them are active.
	/// </summary>
	public static void ClearActions()
	{
		Actions = default;
		LastActions = default;
		CurrentContext.ActionsCleared = ulong.MaxValue;
		NetworkContext.PendingNetworkActions = 0;
	}

	/// <summary>
	/// Clears the current input actions, so that none of them are active. Unlike ClearActions
	/// this will unpress the buttons, so they won't be active again until they're pressed again.
	/// </summary>
	public static void ReleaseActions() => ReleaseActions( ulong.MaxValue );

	/// <summary>
	/// Releases the action, and it won't be active again until it's pressed again.
	/// </summary>
	public static void ReleaseAction( string name )
	{
		var index = GetActionIndexOrWarn( name );
		if ( index >= 0 )
			ReleaseActions( 1UL << index );
	}

	private static void ReleaseActions( ulong mask )
	{
		foreach ( var e in Contexts )
		{
			e.ActionsCurrent &= ~mask;
			e.ActionsPrevious &= ~mask;
			e.AccumActionsPressed &= ~mask;
			e.AccumActionsRepressed &= ~mask;
			e.PendingNetworkActions &= ~mask;
		}
	}

	/// <summary>
	/// Activates / Deactivates an action when building input.
	/// </summary>
	/// <param name="index"></param>
	/// <param name="down"></param>
	internal static void SetAction( int index, bool down )
	{
		if ( index == -1 ) return;

		var mask = 1UL << index;

		if ( down )
		{
			Actions |= mask;
			CurrentContext.ActionsCleared &= ~mask;

			// Game-set actions last for this context, but their press must survive until the next send.
			NetworkContext.PendingNetworkActions |= mask;
		}
		else
		{
			Actions &= ~mask;
			CurrentContext.ActionsCleared |= mask;
		}
	}

	/// <summary>
	/// Activates / Deactivates the previous action when building input.
	/// </summary>
	/// <param name="index"></param>
	/// <param name="down"></param>
	internal static void SetLastAction( int index, bool down )
	{
		if ( index == -1 ) return;

		if ( down ) LastActions |= 1UL << index;
		else LastActions &= ~(1UL << index);
	}

	static InputAction FindInputActionByName( string action )
	{
		// A loop: every key press and release looks actions up, and a predicate capturing the name allocated each time
		if ( InputActions is not { } actions ) return null;
		foreach ( var x in actions )
		{
			if ( string.Equals( x.Name, action, StringComparison.OrdinalIgnoreCase ) ) return x;
		}

		return null;
	}

	static HashSet<string> activeButtons = new HashSet<string>();

	/// <summary>
	/// Called when a compatible button is pressed.
	/// </summary>
	internal static void OnButton( ButtonCode code, string button, bool down )
	{
		foreach ( var context in Contexts )
		{
			if ( down )
			{
				context.AccumKeysPressed.Add( code );
				context.AccumKeysReleased.Remove( code );
			}
			else
			{
				context.AccumKeysReleased.Add( code );
			}
		}

		if ( InputActions == null )
		{
			activeButtons.Clear();
			return;
		}

		if ( down )
		{
			activeButtons.Add( button );
		}
		else if ( !activeButtons.Remove( button ) )
		{
			return;
		}

		string loadedGame = Application.GameIdent;

		if ( string.IsNullOrEmpty( loadedGame ) ) loadedGame = "common";

		var collection = InputBinds.FindCollection( loadedGame );

		UsingController = false;

		bool handled = false;

		//
		// Find any actions that contain this button
		//
		foreach ( var bind in collection.EnumerateWithButton( button ) )
		{
			var action = FindInputActionByName( bind.Name );

			if ( action == null ) continue;

			// For the action to be active we need a bind with this button and all the other buttons in the bind
			if ( down && !bind.Test( button, activeButtons ) )
				continue;

			// One of the binds for this action passed - so don't do anything
			if ( !down && bind.Test( button, activeButtons ) )
				continue;

			var mask = 1UL << GetActionIndex( action );

			foreach ( var context in Contexts )
			{
				if ( !IsControllerContext( context ) )
					context.AccumulateAction( mask, down );
			}

			handled = true;
		}

		if ( !handled )
		{
			OnUnhandledButton( code, button, down );
		}
	}

	static void OnUnhandledButton( ButtonCode code, string button, bool down )
	{
		if ( !down ) return;

		var binding = Sandbox.Engine.KeyBindings.GetBinding( code );
		if ( string.IsNullOrEmpty( binding ) ) return;

		ConVarSystem.Run( $"{binding}\n" );
	}

	/// <summary>
	/// Returns true if the given context belongs to a controller
	/// </summary>
	private static bool IsControllerContext( Context context )
	{
		// Not Any - the predicate would capture context and allocate a closure every call.
		foreach ( var c in Controller.All )
		{
			if ( c.InputContext == context ) return true;
		}

		return false;
	}

	internal static InputSettings InputSettings { get; set; }

	internal static List<InputAction> InputActions => InputSettings?.Actions;

	/// <summary>
	/// Copies all input actions to be used publicly
	/// </summary>
	/// <returns></returns>
	public static IEnumerable<InputAction> GetActions() => InputActions.Select( x => new InputAction( x.Name, x.KeyboardCode, x.GamepadCode, x.GroupName, x.Title ) );

	/// <summary>
	/// Names of all actions from the current game's input settings.
	/// </summary>
	public static IEnumerable<string> ActionNames => InputActions?.Select( x => x.Name ) ?? Array.Empty<string>();

	/// <summary>
	/// Finds the <see cref="InputAction.GroupName"/> of the given action.
	/// </summary>
	/// <param name="action">Action name to find the group name of.</param>
	public static string GetGroupName( string action ) => FindInputActionByName( action )?.GroupName;

	/// <summary>
	/// The bind collection that belongs to the currently loaded game.
	/// </summary>
	static BindCollection CurrentBinds
	{
		get
		{
			var ident = Application.GameIdent;

			if ( string.IsNullOrEmpty( ident ) )
				ident = "common";

			return InputBinds.FindCollection( ident );
		}
	}

	/// <summary>
	/// Get the button combo bound to an action, e.g. <c>"ctrl + a"</c>.
	/// </summary>
	/// <remarks>
	/// Resolution order: the game's bind, then the shared "common" collection (unless
	/// <paramref name="fallbackToCommon"/> is <see langword="false"/>), then the action's default key.
	/// Returns <see langword="null"/> when nothing is bound.
	/// </remarks>
	public static string GetBind( string actionName, int slot = 0, bool fallbackToCommon = true )
	{
		var collection = CurrentBinds;
		var value = collection.Get( actionName, slot );

		if ( !string.IsNullOrWhiteSpace( value ) )
			return value;

		if ( fallbackToCommon )
		{
			var commonValue = InputBinds.FindCollection( "common" ).Get( actionName, slot );

			if ( !string.IsNullOrWhiteSpace( commonValue ) )
				return commonValue;
		}

		var action = FindInputActionByName( actionName );
		return slot == 0 ? action?.KeyboardCode : null;
	}

	/// <summary>
	/// Get every bind for the loaded game, keyed by action name.
	/// </summary>
	/// <remarks>
	/// Each value has two entries, one per slot; empty entries mean unbound. Values can be
	/// passed straight back to <see cref="SetBind"/>.
	/// </remarks>
	public static Dictionary<string, string[]> GetAllBinds()
	{
		var collection = CurrentBinds;
		var result = new Dictionary<string, string[]>( StringComparer.OrdinalIgnoreCase );

		foreach ( var (name, bind) in collection.Actions )
		{
			var slots = new string[bind.Slots.Length];

			for ( int i = 0; i < bind.Slots.Length; i++ )
			{
				slots[i] = bind.Get( i ).FullString;
			}

			result[name] = slots;
		}

		return result;
	}

	/// <summary>
	/// Bind the button combo to an action.
	/// </summary>
	/// <remarks>
	/// Takes effect immediately. Use <see cref="SaveBinds"/> to persist across restarts, or
	/// <see cref="ResetBinds"/> to restore defaults. Pass <see langword="null"/> to clear a slot.
	/// </remarks>
	public static void SetBind( string actionName, string buttonName, int slot = 0 )
	{
		CurrentBinds.Set( actionName, slot, buttonName );
	}

	/// <summary>
	/// Restore every bind to its default and persist it.
	/// </summary>
	public static void ResetBinds()
	{
		var collection = CurrentBinds;
		collection.ResetToDefaults();
		collection.SaveToDisk();
	}

	/// <summary>
	/// Persist the binds to disk, so they survive a restart.
	/// </summary>
	public static void SaveBinds()
	{
		CurrentBinds.SaveToDisk();
	}

	/// <summary>
	/// Read the config from this source
	/// </summary>
	internal static void ReadConfig( InputSettings inputConfig )
	{
		InputSettings = inputConfig;

		InputSettings ??= new InputSettings();

		// if there's nothing in the list, we want to init to the defaults
		if ( InputSettings?.Actions?.Count == 0 )
		{
			InputSettings.InitDefault();
		}

		MissingActions.Clear();

		if ( string.IsNullOrEmpty( Application.GameIdent ) || InputActions is null )
			return;

		// Tell the binding system about the new binds so it can set defaults properly
		var collection = InputBinds.FindCollection( Application.GameIdent );
		collection.UpdateActions( InputActions );
	}
}
