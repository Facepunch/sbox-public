using System.Runtime.InteropServices;
using System.Text.Json;
using static Facepunch.XR.OpenXR;

namespace Facepunch.XR;

/// <summary>
/// The controller actions, from an action manifest.
/// </summary>
internal sealed unsafe partial class XRInstance
{
	internal readonly record struct ActionInfo( nint Handle, XrActionType Type );

	// The action sets and actions are used on both hands: an action is bound to a hand by the profile that suggests it
	static readonly string[] HandPaths = ["/user/hand/left", "/user/hand/right"];

	/// <summary>
	/// The actions by their full names: <c>/actions/{set}/in/{name}</c>, or <c>out</c> for vibration.
	/// </summary>
	internal readonly Dictionary<string, ActionInfo> Actions = new();
	internal readonly List<nint> ActionSets = [];

	/// <summary>
	/// The subaction paths of the hands, by <c>InputSource</c>.
	/// </summary>
	internal ulong[] Hands;

	/// <summary>
	/// The vibration action, if there is one.
	/// </summary>
	internal nint Haptics;

	/// <summary>
	/// The manifest names action sets, each with its controllers' binding files beside it (or the bindings themselves). A
	/// binding file gives its interaction profile and binds actions by name, each to a path on both hands ("path") or on the
	/// hands given ("paths"). Every action is made once, and every profile suggests its own bindings: the runtime picks the
	/// one for the controllers connected.
	/// </summary>
	bool LoadBindings( string manifestPath )
	{
		try
		{
			Hands = [GetPath( HandPaths[0] ), GetPath( HandPaths[1] )];

			var folder = manifestPath[..(manifestPath.LastIndexOf( '/' ) + 1)];
			using var manifest = JsonDocument.Parse( EngineFileSystem.CoreContent.ReadAllText( manifestPath ) );

			foreach ( var set in manifest.RootElement.GetProperty( "action_sets" ).EnumerateArray() )
			{
				var setName = set.GetProperty( "name" ).GetString();
				var actionSet = CreateActionSet( setName, set.GetProperty( "localized_name" ).GetString() );
				ActionSets.Add( actionSet );

				var actions = new Dictionary<string, nint>();

				foreach ( var controller in set.GetProperty( "controllers" ).EnumerateArray() )
				{
					using var file = controller.ValueKind == JsonValueKind.String
						? JsonDocument.Parse( EngineFileSystem.CoreContent.ReadAllText( folder + controller.GetString() ) )
						: null;

					var profile = file?.RootElement ?? controller;
					var bindings = new List<XrActionSuggestedBinding>();

					foreach ( var action in profile.GetProperty( "actions" ).EnumerateArray() )
					{
						var name = action.GetProperty( "name" ).GetString();

						if ( !actions.TryGetValue( name, out var handle ) )
						{
							handle = CreateAction( actionSet, setName, action, name );
							actions[name] = handle;
						}

						foreach ( var (hand, path) in GetBindingPaths( action ) )
							bindings.Add( new XrActionSuggestedBinding { action = handle, binding = GetPath( hand + path ) } );
					}

					SuggestBindings( profile.GetProperty( "profile" ).GetString(), bindings );
				}
			}

			return ActionSets.Count > 0 || Fail( "The action manifest has no action sets" );
		}
		catch ( Exception e )
		{
			return Fail( $"Failed to read the controller bindings: {e.Message}" );
		}
	}

	static bool Fail( string message )
	{
		XrLog.Warning( message );
		return false;
	}

	/// <summary>
	/// The hands an action is bound on, and its path on each.
	/// </summary>
	static IEnumerable<(string Hand, string Path)> GetBindingPaths( JsonElement action )
	{
		if ( action.TryGetProperty( "path", out var path ) )
		{
			foreach ( var hand in HandPaths )
				yield return (hand, path.GetString());
		}
		else if ( action.TryGetProperty( "paths", out var paths ) )
		{
			foreach ( var hand in paths.EnumerateObject() )
				yield return (hand.Name, hand.Value.GetString());
		}
	}

	nint CreateActionSet( string name, string localizedName )
	{
		var info = new XrActionSetCreateInfo();
		Write( info.actionSetName, 64, name );
		Write( info.localizedActionSetName, 128, localizedName );

		nint actionSet;
		Check( xrCreateActionSet( Handle, &info, &actionSet ), "Failed to create an action set" );
		return actionSet;
	}

	nint CreateAction( nint actionSet, string setName, JsonElement json, string name )
	{
		var type = json.GetProperty( "type" ).GetString() switch
		{
			"float" => XrActionType.FloatInput,
			"vector2" => XrActionType.Vector2fInput,
			"pose" => XrActionType.PoseInput,
			"vibration" => XrActionType.VibrationOutput,
			_ => XrActionType.BooleanInput,
		};

		fixed ( ulong* hands = Hands )
		{
			var info = new XrActionCreateInfo { actionType = type, countSubactionPaths = 2, subactionPaths = hands };
			Write( info.actionName, 64, name );
			Write( info.localizedActionName, 128, json.GetProperty( "localized_name" ).GetString() );

			nint action;
			Check( xrCreateAction( actionSet, &info, &action ), "Failed to create an action" );

			var direction = type == XrActionType.VibrationOutput ? "out" : "in";
			Actions[$"/actions/{setName}/{direction}/{name}"] = new ActionInfo( action, type );

			if ( type == XrActionType.VibrationOutput )
				Haptics = action;

			return action;
		}
	}

	/// <summary>
	/// A runtime that doesn't know a profile, or one of its paths, turns down that profile alone.
	/// </summary>
	void SuggestBindings( string profile, List<XrActionSuggestedBinding> bindings )
	{
		var info = new XrInteractionProfileSuggestedBinding
		{
			interactionProfile = GetPath( profile ),
			countSuggestedBindings = (uint)bindings.Count,
		};

		fixed ( XrActionSuggestedBinding* p = CollectionsMarshal.AsSpan( bindings ) )
		{
			info.suggestedBindings = p;

			var result = xrSuggestInteractionProfileBindings( Handle, &info );
			if ( result < 0 )
				XrLog.Warning( $"The runtime turned down the bindings for {profile} [{result}]" );
		}
	}
}
