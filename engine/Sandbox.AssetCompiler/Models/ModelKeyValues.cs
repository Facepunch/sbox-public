using System.Text.Json;
using Sandbox.AssetCompiler.Resources;

namespace Sandbox.AssetCompiler.Models;

/// <summary>
/// The key values inside a model, which the engine and games look up by name: its game data, the pieces it breaks into, what
/// constrains its bones, and what's in its .meta file.
/// </summary>
static class ModelKeyValues
{
	static readonly Kv3Header header = new( "text", "e21c7f3c-8a33-41c5-9977-a76d3a32aa0d", "vmdlkeys3", "141d1e66-eebf-4440-be28-a74cd93426eb" );

	/// <summary>
	/// A model's key values as text, or nothing if it has none. Resources they name are referenced. This is from after the
	/// model's modifiers.
	/// </summary>
	public static string Text( ModelContents model )
	{
		var keys = new Kv3ObjectValue();
		foreach ( var list in (string[])["GameDataList", "BreakPieceList", "AnimConstraintList"] )
		{
			foreach ( var node in model.Document.Singleton( list ).InFolders ) Add( model, node, keys );
		}
		ModelIkData.Add( model, keys );
		AddRoot( model, keys );
		ModelConstraints.Add( model, keys );
		AddMorphFrames( model, keys );

		// A .meta file isn't enough for a model to have any
		if ( keys.Members.Count == 0 ) return "";
		foreach ( var name in Kv3Format.References( keys ) ) Checked( () => model.Context.AddReference( name ) );
		if ( Meta( model.Context ) is Kv3ObjectValue meta ) Merge( keys, meta );
		return Kv3TextSerializer.Write( new Kv3Document( header, keys ) );
	}

	static void Add( ModelContents model, ModelNode node, Kv3ObjectValue keys )
	{
		var data = node.Data;
		switch ( node.Kind )
		{
			case "BreakPieceExternal":
				keys.ListOf( "break_list" ).Add( BreakPiece( node ) );
				break;
			case "RawGameKeys":
				AddRaw( model, node, keys );
				break;
			case "MovementSettings":
				keys.Set( "MovementSettings", MovementSettings( data.Get( "movementsettings" ) ) );
				break;
			case "LookAtChain":
				keys.TableOf( "LookAtList" ).Set( node.Name, new Kv3ObjectValue
				{
					{ "name", node.Name },
					{ "bones", Kv3Format.List( data.Get( "lookat_chain" ).GetArray( "bones" ), x => new Kv3ObjectValue { { "name", x.GetString( "name" ) }, { "weight", x.GetFloat( "weight" ) } } ) },
				} );
				break;
			case "SlopeTrace":
				keys.ListOf( "SlopeTrace" ).Add( new Kv3ObjectValue { { "m_vTraceOffset", Kv3Format.Vector( data.Get( "m_Settings" ).GetVector3( "m_vTraceOffset", new( 0, 0, 20 ) ) ) } } );
				break;
			case "Feet":
				foreach ( var foot in node.InFolders.Where( x => x.Kind == "Foot" ) ) keys.TableOf( "FeetSettings" ).Set( foot.Name, Foot( model, foot ) );
				break;
			case "SkeletalInputSettings":
				if ( ModelHand.Settings( model, node ) is { } hand ) keys.Set( "SkeletalInputSettings", hand );
				break;
			default:
				if ( node.Is( "GenericGameData" ) ) ModelGameData.Add( model, node, keys );
				break;
		}
	}

	/// <summary>What the document itself says goes with the model.</summary>
	static void AddRoot( ModelContents model, Kv3ObjectValue keys )
	{
		var root = model.Document.Root.Data;
		Add( "anim_graph_name", "anim_graph_resource", false );
		Add( "animation_graph_name", "animation_graph_resource", true );
		Add( "skeleton_name", "skeleton_resource", true );
		Add( "base_model_name", "base_model_resource", false );

		void Add( string from, string to, bool hasId ) => Checked( () =>
		{
			if ( !hasId )
			{
				if ( root.GetString( from ) is { Length: > 0 } name ) keys.Set( to, Kv3Format.Resource( name ) );
			}
			else if ( ResourceReference.Read( model.Context, root.Get( from ) ) is { Name.Length: > 0 } reference ) keys.Set( to, reference.ToKv3() );
		} );
	}

	/// <summary>Something that names a resource, which can be written in ways that can't be one.</summary>
	static void Checked( Action action )
	{
		try
		{
			action();
		}
		catch ( ArgumentException exception )
		{
			throw new CompileException( exception.Message, exception );
		}
	}

	static Kv3Value BreakPiece( ModelNode node )
	{
		var data = node.Data;
		var piece = new Kv3ObjectValue
		{
			{ "piece_name", node.Name },
			{ "model", Kv3Format.Resource( data.GetString( "model" ) ) },
			{ "collision_tags", data.GetString( "collision_tags", "debris" ) },
			{ "offset", Kv3Format.Vector( data.GetVector3( "offset" ) ) },
			{ "fadetime", data.GetFloat( "fadetime", 20 ) },
			{ "random_spawn_chance", data.GetFloat( "random_spawn_chance", 1 ) },
			{ "is_essential_piece", data.GetBool( "is_essential_piece" ) },
			{ "clientonly", data.GetBool( "clientonly" ) },
		};
		switch ( data.GetString( "placement_mode" ).ToLowerInvariant() )
		{
			case "bone":
				piece.Add( "placementbone", data.GetString( "placement_bone" ) );
				break;
			case "attachment":
				piece.Add( "placementattachment", data.GetString( "placement_attach" ) );
				break;
		}
		return piece;
	}

	/// <summary>Key values someone wrote as text.</summary>
	static void AddRaw( ModelContents model, ModelNode node, Kv3ObjectValue keys )
	{
		var (key, text) = (node.Data.GetString( "model_subkey" ), node.Data.GetString( "key_value_text" ));
		if ( key.Length == 0 || text.Length == 0 ) return;
		try
		{
			keys.Set( key, Kv3TextSerializer.ParseValue( text ) );
		}
		catch ( Kv3ParseException exception )
		{
			model.Warning( $"It's left out, as its text can't be read: {exception.Message}", node );
		}
	}

	static Kv3Value MovementSettings( Kv3Value data ) => new Kv3ObjectValue
	{
		{ "name", data.GetString( "name" ) },
		{ "speeds", Kv3Format.List( data.GetArray( "speeds" ), x => new Kv3ObjectValue { { "name", x.GetString( "name" ) }, { "speed", x.GetFloat( "speed", 100 ) } } ) },
		{ "runspeed", data.GetFloat( "runspeed", 150 ) },
		{ "walkspeed", data.GetFloat( "walkspeed", 75 ) },
		{ "maxSpringTension", data.GetFloat( "maxSpringTension", 100 ) },
		{ "springConstant", data.GetFloat( "springConstant", 10 ) },
		{ "useSmoothPaths", data.GetBool( "useSmoothPaths", true ) },
		{ "useMotionDamping", data.GetBool( "useMotionDamping" ) },
		{ "sharpStartAngle", data.GetFloat( "sharpStartAngle", 180 ) },
		{ "m_vTraceScale", Kv3Format.Vector( data.GetVector3( "m_vTraceScale", Vector3.One ) ) },
	};

	/// <summary>A foot, with how long it is and which way it points in the model.</summary>
	static Kv3Value Foot( ModelContents model, ModelNode node )
	{
		var data = node.Data;
		var (ball, heel) = (data.GetVector3( "balloffset" ), data.GetVector3( "heeloffset" ));
		var (length, direction) = (-1f, 0f);
		if ( model.Bones.Find( data.GetString( "anklebone" ) ) is { World: var ankle } )
		{
			var (from, to) = (ankle.PointToWorld( ball ), ankle.PointToWorld( heel ));
			if ( data.GetBool( "autolevel", true ) )
			{
				// Flat on the ground, as the model stands
				from.z = to.z = (from.z + to.z) / 2;
				(ball, heel) = (ankle.PointToLocal( from ), ankle.PointToLocal( to ));
			}

			var along = to - from;
			length = along.AlmostEqual( Vector3.Zero, 0.001f ) ? 0 : along.Length;
			direction = length == 0 ? 0 : MathF.Atan2( along.y, along.x ).RadianToDegree();
		}

		return new Kv3ObjectValue
		{
			{ "m_name", node.Name },
			{ "m_ankleBoneName", data.GetString( "anklebone" ) },
			{ "m_toeBoneName", data.GetString( "toebone" ) },
			{ "m_vBallOffset", Kv3Format.Vector( ball ) },
			{ "m_vHeelOffset", Kv3Format.Vector( heel ) },
			{ "m_flFootLength", length },
			{ "m_flBindPoseDirectionMS", direction },
			{ "m_flTraceHeight", data.GetFloat( "traceheight", 40 ) },
			{ "m_flTraceRadius", data.GetFloat( "traceradius", 4 ) },
		};
	}

	/// <summary>Named poses of the face, each as how much there is of each morph.</summary>
	static void AddMorphFrames( ModelContents model, Kv3ObjectValue keys )
	{
		foreach ( var node in model.Document.Root.Below.Where( x => x.Kind == "MorphFrame" ) )
		{
			var weights = new Kv3ObjectValue();
			foreach ( var weight in node.Data.GetArray( "morph_weights" ).Where( x => x.GetFloat( "weight" ) != 0 ).OrderBy( x => x.GetString( "morph" ), StringComparer.Ordinal ) )
			{
				weights.Set( weight.GetString( "morph" ), weight.GetFloat( "weight" ) );
			}
			// One that moves nothing isn't a table, which is how the engine knows to skip it
			keys.TableOf( "morph_frames" ).Set( node.Name, weights.Members.Count > 0 ? weights : Kv3NullValue.Instance );
		}
	}

	/// <summary>What the .meta file next to the source says, or null.</summary>
	static Kv3Value Meta( CompileContext context )
	{
		if ( context.ReadInputText( context.Source.FullPath + ".meta", optional: true ) is not { } text ) return null;
		try
		{
			using var json = JsonDocument.Parse( text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip } );
			return ToKv3( json.RootElement );
		}
		catch ( JsonException exception )
		{
			context.Warning( $"Its .meta file is ignored, as it can't be read: {exception.Message}" );
			return null;
		}
	}

	static Kv3Value ToKv3( JsonElement json )
	{
		switch ( json.ValueKind )
		{
			case JsonValueKind.Object:
				var members = new Kv3ObjectValue();
				foreach ( var member in json.EnumerateObject() ) members.Set( member.Name, ToKv3( member.Value ) );
				return members;
			case JsonValueKind.Array:
				return Kv3Format.List( json.EnumerateArray(), ToKv3 );
			case JsonValueKind.String:
				return json.GetString();
			case JsonValueKind.Number:
				return json.TryGetInt64( out var whole ) ? whole : json.GetDouble();
			case JsonValueKind.True or JsonValueKind.False:
				return json.GetBoolean();
			default:
				return Kv3NullValue.Instance;
		}
	}

	/// <summary>Adds members there aren't yet, and items to lists there are.</summary>
	static void Merge( Kv3ObjectValue keys, Kv3ObjectValue more )
	{
		foreach ( var member in more.Members )
		{
			var index = keys.IndexOf( member.Name );
			if ( index < 0 ) keys.Members.Add( member );
			else if ( keys.Members[index].Value is Kv3ArrayValue list && member.Value is Kv3ArrayValue items ) list.Values.AddRange( items.Values );
		}
	}

	/// <summary>Where a member is, or -1. The engine doesn't tell names apart by their case.</summary>
	public static int IndexOf( this Kv3ObjectValue keys, string name ) => keys.Members.FindLastIndex( x => x.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) );

	public static void Set( this Kv3ObjectValue keys, string name, Kv3Value value )
	{
		var index = keys.IndexOf( name );
		if ( index < 0 ) keys.Add( name, value );
		else keys.Members[index] = new( keys.Members[index].Name, value );
	}

	/// <summary>A member that's a list, made if there isn't one.</summary>
	public static Kv3ArrayValue ListOf( this Kv3ObjectValue keys, string name ) => keys.MemberOf<Kv3ArrayValue>( name );

	/// <summary>A member with members of its own, made if there isn't one.</summary>
	public static Kv3ObjectValue TableOf( this Kv3ObjectValue keys, string name ) => keys.MemberOf<Kv3ObjectValue>( name );

	static T MemberOf<T>( this Kv3ObjectValue keys, string name ) where T : Kv3Value, new()
	{
		var index = keys.IndexOf( name );
		if ( index >= 0 && keys.Members[index].Value is T found ) return found;
		var made = new T();
		keys.Set( name, made );
		return made;
	}
}
