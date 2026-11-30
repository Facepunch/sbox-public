using System.Text.Json;

namespace Sandbox.VR.OpenXR;

/// <summary>
/// The action manifest fpxr read (<c>core/cfg/fpxr/actions.json</c> and the controller files it lists), turned into
/// what OpenXR wants: action sets, actions per hand, and suggested bindings per interaction profile.
/// </summary>
internal sealed class XrActionManifest
{
	public const string LeftHand = "/user/hand/left";
	public const string RightHand = "/user/hand/right";

	public record struct Action( string Name, string LocalizedName, XrActionType Type );
	public record struct Binding( string Action, string Path );
	public record struct Profile( string Path, List<Binding> Bindings );

	public string SetName { get; private set; }
	public string LocalizedSetName { get; private set; }
	public List<Action> Actions { get; } = new();
	public List<Profile> Profiles { get; } = new();

	/// <summary>
	/// Reads the manifest. <paramref name="readFile"/> takes a path relative to the manifest's folder; a controller file
	/// it can't read is skipped with a warning, as a missing profile shouldn't stop VR.
	/// </summary>
	public static XrActionManifest Parse( string actionsJson, Func<string, string> readFile, Action<string> warn = null )
	{
		var manifest = new XrActionManifest();

		using var root = JsonDocument.Parse( actionsJson );
		var set = root.RootElement.GetProperty( "action_sets" )[0];

		manifest.SetName = set.GetProperty( "name" ).GetString();
		manifest.LocalizedSetName = set.TryGetProperty( "localized_name", out var setLocalized ) ? setLocalized.GetString() : manifest.SetName;

		foreach ( var controller in set.GetProperty( "controllers" ).EnumerateArray() )
		{
			var file = controller.GetString();
			string text;

			try
			{
				text = readFile( file );
			}
			catch ( Exception e )
			{
				warn?.Invoke( $"Couldn't read controller bindings '{file}': {e.Message}" );
				continue;
			}

			if ( text is null )
			{
				warn?.Invoke( $"Couldn't read controller bindings '{file}'" );
				continue;
			}

			manifest.AddController( text, warn );
		}

		return manifest;
	}

	void AddController( string json, Action<string> warn )
	{
		using var doc = JsonDocument.Parse( json );
		var profile = new Profile( doc.RootElement.GetProperty( "profile" ).GetString(), new() );

		foreach ( var entry in doc.RootElement.GetProperty( "actions" ).EnumerateArray() )
		{
			var name = entry.GetProperty( "name" ).GetString();
			var typeName = entry.GetProperty( "type" ).GetString();

			if ( !TryParseType( typeName, out var type ) )
			{
				warn?.Invoke( $"Action '{name}' in {profile.Path} has an unknown type '{typeName}'" );
				continue;
			}

			var existing = Actions.FindIndex( a => a.Name == name );
			if ( existing < 0 )
			{
				var localized = entry.TryGetProperty( "localized_name", out var l ) ? l.GetString() : name;
				Actions.Add( new Action( name, localized, type ) );
			}
			else if ( Actions[existing].Type != type )
			{
				warn?.Invoke( $"Action '{name}' in {profile.Path} is a {typeName}, but an earlier profile made it a {Actions[existing].Type}" );
				continue;
			}

			// "path" binds the same input on both hands, "paths" binds each hand on its own. A "paths" string is read as "path"
			if ( entry.TryGetProperty( "paths", out var paths ) && paths.ValueKind == JsonValueKind.Object )
			{
				foreach ( var hand in paths.EnumerateObject() )
					profile.Bindings.Add( new Binding( name, hand.Name + hand.Value.GetString() ) );
			}
			else
			{
				var path = entry.TryGetProperty( "path", out var p ) ? p.GetString()
					: paths.ValueKind == JsonValueKind.String ? paths.GetString()
					: null;

				if ( path is null )
				{
					warn?.Invoke( $"Action '{name}' in {profile.Path} has no path" );
					continue;
				}

				profile.Bindings.Add( new Binding( name, LeftHand + path ) );
				profile.Bindings.Add( new Binding( name, RightHand + path ) );
			}
		}

		Profiles.Add( profile );
	}

	static bool TryParseType( string type, out XrActionType result )
	{
		result = type switch
		{
			"boolean" => XrActionType.BooleanInput,
			"float" => XrActionType.FloatInput,
			"vector2" => XrActionType.Vector2fInput,
			"pose" => XrActionType.PoseInput,
			"vibration" => XrActionType.VibrationOutput,
			_ => 0
		};

		return result != 0;
	}
}
