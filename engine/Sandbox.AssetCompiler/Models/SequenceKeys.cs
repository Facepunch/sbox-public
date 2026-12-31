namespace Sandbox.AssetCompiler.Models;

/// <summary>What games and tools read from a sequence: the keys someone wrote for it, and where faces are posed by it.</summary>
static class SequenceKeys
{
	/// <summary>The keys of a sequence's nodes, or null when it has none.</summary>
	public static Kv3ObjectValue Read( ModelContents model, IReadOnlyList<ModelNode> nodes )
	{
		var keys = new Kv3ObjectValue();
		foreach ( var node in nodes.Where( x => x.Kind == "RawGameKeys" ) )
		{
			var text = node.Data.GetString( "key_value_text" );
			if ( text.Length == 0 ) continue;
			try
			{
				Merge( keys, OldKeyValues.Parse( text ) );
			}
			catch ( CompileException exception )
			{
				model.Warning( $"Its keys are left out: {exception.Message}", node );
			}
		}
		foreach ( var node in nodes.Where( x => x.Kind == "FaceposerKeys" ) ) Merge( keys, new() { { "faceposer", Faceposer( node.Data ) } } );
		return keys.Members.Count > 0 ? keys : null;
	}

	static void Merge( Kv3ObjectValue into, Kv3ObjectValue from )
	{
		foreach ( var (name, value) in from.Members.Select( x => (x.Name, x.Value) ) )
		{
			var index = into.Members.FindIndex( x => x.Name == name );
			if ( index < 0 ) into.Add( name, value );
			else if ( into.Members[index].Value is Kv3ObjectValue old && value is Kv3ObjectValue inside ) Merge( old, inside );
			else into.Members[index] = new( name, value );
		}
	}

	static Kv3ObjectValue Faceposer( Kv3Value data )
	{
		int Frame( string name ) => data.GetInt( name, -1 );

		var isGesture = data.GetString( "key_type" ).Equals( "gesture", StringComparison.OrdinalIgnoreCase );
		var (accent, exit, thumbnail) = (Frame( "accent" ), Frame( "exit" ), Frame( "thumbnail_frame" ));
		var exits = exit >= 0 && exit != Frame( "end_loop" );

		var tags = new Kv3ObjectValue { { isGesture ? "in" : "apex", Frame( "entry" ) } };
		if ( accent >= 0 ) tags.Add( "accent", accent );
		tags.Add( "loop", Frame( "start_loop" ) );
		tags.Add( "end", Frame( "end_loop" ) );
		if ( exits ) tags.Add( "out", exit );

		var keys = new Kv3ObjectValue { { "type", isGesture ? "gesture" : "posture" } };
		if ( isGesture )
		{
			keys.Add( "entrytag", "in" );
			keys.Add( "startloop", "loop" );
			keys.Add( "endloop", "end" );
		}
		if ( exits ) keys.Add( "exittags", "out" );
		if ( thumbnail >= 0 ) keys.Add( "thumbnail_frame", thumbnail );
		keys.Add( "tags", tags );
		return keys;
	}
}
