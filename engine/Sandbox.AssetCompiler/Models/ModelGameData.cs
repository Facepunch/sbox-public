using System.Globalization;
using Sandbox.AssetCompiler.Physics;

namespace Sandbox.AssetCompiler.Models;

/// <summary>
/// The game data, break commands and animation events of a model: values that classes in a game's code or a .fgd file define.
/// What a document doesn't set is filled in from the class. One nothing defines, which may be another game's, is compiled as
/// it is.
/// </summary>
static class ModelGameData
{
	const string Bone = "model_bone";

	static GameDataClass FindClass( ModelContents model, string name ) => name.Length == 0 ? null : model.Context.Session.Options.Host?.FindGameData( name );

	static GameDataClass ClassOf( ModelContents model, ModelNode node ) =>
		node.Is( "GenericGameData" ) ? FindClass( model, node.Data.GetString( "game_class" ) )
		: node.Is( "AnimEvent" ) ? FindClass( model, node.Data.GetString( "event_class" ) )
		: null;

	/// <summary>The values that go with an animation event.</summary>
	public static Kv3Value EventKeys( ModelContents model, ModelNode node ) => KeysOf( node, ClassOf( model, node ) ).Clone();

	/// <summary>Adds what a node has to a compiled model's keys.</summary>
	public static void Add( ModelContents model, ModelNode node, Kv3ObjectValue keys )
	{
		var name = node.Data.GetString( "game_class" );
		var type = ClassOf( model, node );
		var data = (Kv3ObjectValue)KeysOf( node, type ).Clone();
		if ( type is not null ) RemoveDefaults( model, data, type );

		if ( node.Is( "BreakCommand" ) )
		{
			data.Set( "break_command", name );
			keys.ListOf( "break_command_list" ).Add( data );
		}
		else if ( name.Length == 0 ) model.Warning( "It's left out, as it doesn't say what it is", node );
		else if ( type is { IsLeftOut: true } ) return;
		else if ( type?.List is { } list ) keys.ListOf( list ).Add( data );
		else keys.Set( name, data );
	}

	/// <summary>The bones a node's data names.</summary>
	public static IEnumerable<string> BonesOf( ModelContents model, ModelNode node )
	{
		var names = new List<string>();
		ChangeBones( model, node, x =>
		{
			names.Add( x );
			return x;
		} );
		return names;
	}

	/// <summary>Gives every bone a node's data names another name.</summary>
	public static void ChangeBones( ModelContents model, ModelNode node, Func<string, string> change )
	{
		if ( ClassOf( model, node ) is not { } type ) return;
		var keys = KeysOf( node, type );
		foreach ( var variable in type.Variables.Where( x => x.Type.Equals( Bone, StringComparison.OrdinalIgnoreCase ) ) )
		{
			if ( keys.GetString( variable.Name ) is { Length: > 0 } name ) keys.Set( variable.Name, change( name ) );
		}
	}

	/// <summary>Resizes the variables that go with the model's size. Its bones have to be where they were before.</summary>
	public static void Resize( ModelContents model, ModelNode node, in ScaleAndMirror by )
	{
		if ( !node.Is( "GenericGameData" ) || ClassOf( model, node ) is not { } type || type.Variables.All( x => x.Scaling == GameDataScaling.None ) ) return;
		var keys = KeysOf( node, type );
		var bone = model.Bones.Find( BonesOf( model, node ).LastOrDefault() )?.World;
		foreach ( var variable in type.Variables.Where( x => x.Scaling != GameDataScaling.None ) )
		{
			var (name, on) = (variable.Name, variable.Scaling == GameDataScaling.Bone ? bone : null);
			switch ( variable.Type.ToLowerInvariant() )
			{
				case "local_point" or "world_point":
					keys.Set( name, Kv3Format.Vector( by.Point( keys.GetVector3( name ), on ) ) );
					break;
				case "angle":
					var angles = by.Child( new( Vector3.Zero, keys.GetAngles( name ) ), on ).Rotation.Angles();
					keys.Set( name, Kv3Format.Vector( new Vector3( angles.pitch, angles.yaw, angles.roll ) ) );
					break;
				// A size rather than a place, so it's never turned
				case "vector":
					keys.Set( name, Kv3Format.Vector( keys.GetVector3( name ) * by.Scale ) );
					break;
				case "vector2":
					keys.Set( name, Kv3Format.Vector( keys.GetVector2( name ) * by.Scale ) );
					break;
				case "float":
					keys.Set( name, keys.GetFloat( name ) * by.Scale );
					break;
			}
		}
	}

	/// <summary>A node's data, with everything its class has in it.</summary>
	static Kv3ObjectValue KeysOf( ModelNode node, GameDataClass type )
	{
		var name = node.Is( "AnimEvent" ) ? "event_keys" : "game_keys";
		if ( node.Data.Get( name ).Untyped() is not Kv3ObjectValue keys ) node.Set( name, keys = new() );
		foreach ( var variable in type?.Variables ?? [] )
		{
			var index = keys.IndexOf( variable.Name );
			if ( index < 0 ) keys.Add( variable.Name, DefaultOf( variable ) );
			else keys.Members[index] = new( variable.Name, keys.Members[index].Value );
		}
		return keys;
	}

	static Kv3Value DefaultOf( GameDataVariable variable )
	{
		var text = DefaultText( variable );
		return KindOf( variable ) switch
		{
			"angle" or "vector" or "world_point" or "local_point" or "color_hdr" => Numbers( 3 ),
			"vector2" => Numbers( 2 ),
			"float" => Number( text ),
			"boolean" or "bool" => bool.TryParse( text, out var flag ) ? flag : Number( text ) != 0,
			// Whatever the class says, it's white
			"color255" => Kv3Format.Vector( new Vector4( 255, 255, 255, 255 ) ),
			"color1" => Kv3Format.Vector( Vector4.One ),
			"resource" or "resource_choices" or "decal" or "sprite" or "studio" or "material" => Kv3Format.Resource( text ),
			"array" => new Kv3ArrayValue(),
			"struct" => new Kv3ObjectValue(),
			"integer" or "int" => (long)Number( text ),
			_ => text,
		};

		Kv3Value Numbers( int count )
		{
			var numbers = text.Split( [' ', ',', '\t', '[', ']'], StringSplitOptions.RemoveEmptyEntries );
			return Kv3Format.List( Enumerable.Range( 0, count ), i => i < numbers.Length ? Number( numbers[i] ) : 0.0 );
		}
	}

	static double Number( string text ) => double.TryParse( text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number ) ? number : 0;

	/// <summary>Its type without what it's a type of ("resource" of "resource:vmdl").</summary>
	static string KindOf( GameDataVariable variable )
	{
		var end = variable.Type.IndexOf( ':' );
		return (end < 0 ? variable.Type : variable.Type[..end]).ToLowerInvariant();
	}

	/// <summary>
	/// Removes the variables that can be nothing and are at their defaults, also in structs and in arrays of them, and then
	/// those that have nothing in them.
	/// </summary>
	static void RemoveDefaults( ModelContents model, Kv3ObjectValue data, GameDataClass type )
	{
		foreach ( var variable in type.Variables )
		{
			var index = data.IndexOf( variable.Name );
			if ( index >= 0 && IsNothing( data.Members[index].Value.Untyped(), variable ) ) data.Members.RemoveAt( index );
		}

		bool IsNothing( Kv3Value value, GameDataVariable variable )
		{
			// What a struct is, or the things in an array
			var inside = value is Kv3ObjectValue or Kv3ArrayValue ? FindClass( model, variable.Type[(variable.Type.LastIndexOf( ':' ) + 1)..] ) : null;
			switch ( value )
			{
				case Kv3ObjectValue members:
					return IsEmpty( members, inside );
				case Kv3ArrayValue list:
					if ( KindOf( variable ) != "array" || inside is null ) return false;
					list.Values.RemoveAll( x => IsEmpty( x, inside ) );
					return list.Values.Count == 0;
				default:
					return variable.IsNullable && TextOf( value ) == DefaultText( variable );
			}
		}

		bool IsEmpty( Kv3Value value, GameDataClass inside )
		{
			if ( value.Untyped() is not Kv3ObjectValue members ) return true;
			if ( inside is not null ) RemoveDefaults( model, members, inside );
			return members.Members.Count == 0;
		}
	}

	/// <summary>A variable's default. Whole numbers are 0 without one.</summary>
	static string DefaultText( GameDataVariable variable ) => KindOf( variable ) is "integer" or "int" or "flags" or "node_dest" or "node_id" or "lod_level"
		? ((long)Number( variable.Default )).ToString( CultureInfo.InvariantCulture ) : variable.Default ?? "";

	/// <summary>A value the way a .fgd file has it.</summary>
	static string TextOf( Kv3Value value ) => value is Kv3DoubleValue { Value: var number } ? number.ToString( "G6", CultureInfo.InvariantCulture ).Replace( 'E', 'e' ) : value.AsString();
}
