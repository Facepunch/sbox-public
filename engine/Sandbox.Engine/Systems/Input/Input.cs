using Sandbox.Engine;
using Sandbox.VR;

namespace Sandbox;

/// <summary>
/// Allows querying of player button presses and other inputs.
/// </summary>
[Expose]
public static partial class Input
{
	/// <summary>
	/// Virtual Reality specific input data.
	/// </summary>
	public static VRInput VR => VRInput.Current;

	/// <summary>
	/// Movement delta from the mouse.
	/// </summary>
	public static Vector2 MouseDelta
	{
		get => Suppressed ? default : CurrentContext.MouseDelta;
		set => CurrentContext.MouseDelta = value;
	}

	/// <summary>
	/// The state of the mouse wheel.
	/// </summary>
	public static Vector2 MouseWheel
	{
		get => Suppressed ? default : CurrentContext.MouseWheel;
		set => CurrentContext.MouseWheel = value;
	}

	/// <summary>
	/// Whether input is in cursor mode. Can be true even when <see cref="Mouse.CursorType"/> is <c>"none"</c>.
	/// </summary>
	public static bool MouseCursorVisible
	{
		get => CurrentContext.MouseCursorVisible;
	}

	static Angles _analogLook;

	/// <summary>
	/// Analog look value from the default input device. This is scaled by Preferences.Sensitivity - so you don't need to scale it afterwards.
	/// </summary>
	[ActionGraphNode( "input.analog.look" ), Category( "Input" ), Icon( "gamepad" )]
	public static Angles AnalogLook
	{
		get => Suppressed ? default : _analogLook;
		set => _analogLook = value;
	}

	static Vector3 _analogMove;

	/// <summary>
	/// Analog move value from the default input device.
	/// </summary>
	[ActionGraphNode( "input.analog.move" ), Category( "Input" ), Icon( "gamepad" )]
	public static Vector3 AnalogMove
	{
		get => Suppressed ? default : _analogMove;
		set => _analogMove = value;
	}


	internal static void AddMouseMovement( Vector2 delta )
	{
		foreach ( var e in Contexts )
		{
			e.AccumMouseDelta += delta;
		}
	}

	internal static void AddMouseWheel( Vector2 delta )
	{
		foreach ( var e in Contexts )
		{
			e.AccumMouseWheel += delta;
		}
	}

	/// <summary>
	/// Degrees turned per mouse count at a sensitivity of 1. Independent of the window's size, and matches how a
	/// 1920 pixel wide window felt when look was scaled by it.
	/// </summary>
	const float MouseLookDegrees = 10.0f / 960.0f;

	/// <summary>
	/// Computes AnalogLook from mouse delta and user preferences.
	/// </summary>
	private static void ComputeAnalogLook()
	{
		var scale = Preferences.Sensitivity * MouseLookDegrees;

		AnalogLook = new( MouseDelta.y * scale, -MouseDelta.x * scale, 0 );

		if ( MouseCursorVisible )
			AnalogLook = default;

		if ( Preferences.InvertMousePitch )
			AnalogLook = AnalogLook.WithPitch( -AnalogLook.pitch );

		if ( Preferences.InvertMouseYaw )
			AnalogLook = AnalogLook.WithYaw( -AnalogLook.yaw );
	}

	/// <summary>
	/// Computes AnalogMove from movement action bindings.
	/// </summary>
	private static void ComputeAnalogMove()
	{
		// garry: do we need to smooth these or something?
		// They were smoothed in the old input code, but I think
		// we leave them as raw as possible now and let games decide
		AnalogMove = 0;
		if ( Down( "forward", false ) ) AnalogMove += Vector3.Forward;
		if ( Down( "backward", false ) ) AnalogMove += Vector3.Backward;
		if ( Down( "left", false ) ) AnalogMove += Vector3.Left;
		if ( Down( "right", false ) ) AnalogMove += Vector3.Right;
	}

	/// <summary>
	/// Called multiple times between ticks.
	/// </summary>
	internal static void Process()
	{
		// Reset suppression flag
		Suppressed = false;

		// Flip all controller input contexts
		foreach ( var controller in Controller.All )
		{
			controller.InputContext?.Flip();
		}

		CurrentContext.MouseCursorVisible = InputRouter.MouseCursorVisible;

		// Compute analogs
		ComputeAnalogLook();
		ComputeAnalogMove();

		// Overlay controller analogs
		ProcessControllerInput();
	}

	/// <summary>
	/// Current state of the current input device's motion sensor(s) if supported.
	/// This is only supported on: Dualshock 4+, Switch Controllers, Steam Controller, Steam Deck.
	/// </summary>
	public static InputMotionData MotionData { get; internal set; }

	/// <inheritdoc cref="GetButtonOrigin( string, bool )"/>
	internal static string GetButtonOrigin( InputAction action, bool ignoreController = false )
	{
		if ( Application.IsHeadless ) return action.KeyboardCode;

		if ( UsingController && !ignoreController )
		{
			return action.GamepadCode == GamepadCode.None ? null : action.GamepadCode.ToString();
		}

		string loadedGame = Application.GameIdent;

		if ( string.IsNullOrEmpty( loadedGame ) ) loadedGame = "common";
		var collection = InputBinds.FindCollection( loadedGame );

		// The default if it's never been bound. Settings fills the first slot before the second, but a bind set in code might not.

		var bind = collection.GetBind( action.Name, create: false );
		var buttons = bind is null ? action.KeyboardCode : bind.Get( 0 ).FullString;
		if ( string.IsNullOrWhiteSpace( buttons ) ) buttons = bind?.Get( 1 ).FullString;

		return string.IsNullOrWhiteSpace( buttons ) ? null : GetLocalBindName( buttons );
	}

	/// <summary>
	/// <see cref="GetLocalKeyName"/> for each button in a bind, which can be several held together like <c>ctrl + v</c>.
	/// </summary>
	private static string GetLocalBindName( string buttons )
	{
		var keys = Sandbox.Engine.BindCollection.BindEntry.SplitButtons( buttons );
		return keys.Length == 1 ? GetLocalKeyName( keys[0] ) : string.Join( " + ", keys.Select( GetLocalKeyName ) );
	}

	/// <summary>
	/// Returns the name of a key bound to this InputAction
	/// <example>For example:
	/// <code>Input.GetButtonOrigin( "Undo" )</code>
	/// could return <c>SPACE</c> if using keyboard or <c>A Button</c> when using a controller.
	/// </example>
	/// </summary>
	/// <remarks>
	/// This will return <see langword="null"/> if there's no such action, or nothing is bound to it.
	/// </remarks>
	public static string GetButtonOrigin( string name, bool ignoreController = false )
	{
		if ( Application.IsHeadless ) return name;

		if ( string.IsNullOrWhiteSpace( name ) ) return null;

		// HUDs ask every frame: warn once per missing action, like Down/Pressed
		var index = GetActionIndex( name );
		if ( index == -1 )
		{
			if ( MissingActions.Add( name ) )
				Log.Warning( $"Couldn't find Input Action called \"{name}\"" );
			return null;
		}

		return GetButtonOrigin( InputActions[index], ignoreController );
	}

	/// <summary>
	/// Convert a button code to its user-facing keyname (our best guess at what's painted on the physical key cap)
	/// </summary>
	internal static string GetLocalKeyName( string key )
	{
		if ( Application.IsHeadless ) return key;
		var buttonCode = Sandbox.Engine.KeyTranslation.StringToButtonCode( key );
		return Sandbox.Engine.KeyTranslation.GetKeyDisplayName( buttonCode );
	}
}
