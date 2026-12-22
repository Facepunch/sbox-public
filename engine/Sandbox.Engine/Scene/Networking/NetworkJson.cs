using Facepunch.ActionGraphs;
using Sandbox.Engine;
using System.Buffers;
using System.Text.Json;

namespace Sandbox;

/// <summary>
/// Writes the JSON that <see cref="GameObject.Serialize"/> followed by ToJsonString gives for network options, as UTF-8
/// bytes without building a node tree. Create messages, refreshes and join snapshots send a lot of it.
/// </summary>
internal static class NetworkJson
{
	internal sealed class Writers
	{
		readonly ArrayBufferWriter<byte> _output = new( 4096 );
		readonly ArrayBufferWriter<byte> _value = new( 256 );

		public readonly Utf8JsonWriter Writer;
		public readonly Utf8JsonWriter ValueWriter;
		public readonly HashSet<string> Keys = new();
		bool deferStrings;
		List<(int Offset, string Text)> strings;
		public bool InUse;

		public Writers()
		{
			// Default options, like JsonNode.ToJsonString()
			Writer = new Utf8JsonWriter( _output );
			ValueWriter = new Utf8JsonWriter( _value );
		}

		public void Begin( bool deferStrings = false )
		{
			this.deferStrings = deferStrings;
			strings = null;
			_output.ResetWrittenCount();
			Writer.Reset( _output );
		}

		public byte[] End( SnapshotCapture capture = null )
		{
			Writer.Flush();
			var data = _output.WrittenSpan.ToArray();
			if ( strings is not null )
			{
				capture.DeferStrings( data, strings );
				strings = null;
			}
			return data;
		}

		public void WriteString( string key, string text )
		{
			if ( !deferStrings || text.Length < 4096 )
			{
				Writer.WriteString( key, text );
				return;
			}

			// Strings are immutable. Leave an empty string and capture its exact offset
			// so escaping and encoding a large property can wait for the worker.
			Writer.WriteString( key, "" );
			(strings ??= []).Add( (checked((int)Writer.BytesCommitted + Writer.BytesPending - 2), text) );
		}

		/// <summary>
		/// Serialize one member value on its own, so a value that throws halfway doesn't break the object around it.
		/// </summary>
		public ReadOnlySpan<byte> WriteValue( object value, Type type )
		{
			_value.ResetWrittenCount();
			ValueWriter.Reset( _value );

			if ( value is IJsonPopulator populator )
			{
				var node = populator.Serialize();
				if ( node is null ) ValueWriter.WriteNullValue();
				else node.WriteTo( ValueWriter );
			}
			else
			{
				JsonSerializer.Serialize( ValueWriter, value, type, Json.options );
			}

			ValueWriter.Flush();
			return _value.WrittenSpan;
		}
	}

	// Omits the target of embedded Action Graphs, like Serialize
	internal static readonly InputDefinition Target = InputDefinition.Target( typeof( GameObject ) );

	[ThreadStatic] static Writers _cached;

	static Writers Rent( bool deferStrings = false )
	{
		var writers = _cached is { InUse: false } cached ? cached : new Writers();
		_cached ??= writers;
		writers.InUse = true;
		writers.Begin( deferStrings );
		return writers;
	}

	/// <summary>
	/// Null when the object isn't saved with these options, like <see cref="GameObject.Serialize"/>.
	/// </summary>
	public static byte[] Serialize( GameObject go, GameObject.SerializeOptions options, SnapshotCapture capture = null )
	{
		if ( !options.ShouldSave( go ) ) return null;

		// A subclass may override Serialize, which only the node path runs
		if ( go.GetType() != typeof( GameObject ) )
			return go.Serialize( options ) is { } node ? JsonSerializer.SerializeToUtf8Bytes( node ) : null;

		var writers = Rent( capture is not null );

		try
		{
			go.WriteNetworkJson( writers, options );
			return writers.End( capture );
		}
		catch ( Exception e )
		{
			// Something threw where the nodes would have skipped just that part, they know how
			Log.Warning( e, $"Exception when writing network json for {go}, serializing it the slow way" );
			return go.Serialize( options ) is { } json ? JsonSerializer.SerializeToUtf8Bytes( json ) : null;
		}
		finally
		{
			writers.InUse = false;
		}
	}

	/// <summary>
	/// What <see cref="Scene.Serialize"/> followed by ToJsonString gives, for a join snapshot.
	/// </summary>
	public static byte[] Serialize( Scene scene, GameObject.SerializeOptions options, SnapshotCapture capture = null )
	{
		// A prefab scene serializes as its root object, and a subclass may override Serialize: only the node path runs those
		if ( scene.GetType() != typeof( Scene ) )
			return JsonSerializer.SerializeToUtf8Bytes( scene.Serialize( options ) );

		// Not the cached writers: they'd keep a whole scene's worth of buffer for the rest of the session
		var writers = new Writers();
		writers.Begin( deferStrings: capture is not null );

		try
		{
			scene.WriteNetworkJsonScene( writers, options );
			return writers.End( capture );
		}
		catch ( Exception )
		{
			// Something threw where the nodes would have skipped just that part, they know how
			return JsonSerializer.SerializeToUtf8Bytes( scene.Serialize( options ) );
		}
	}

	/// <inheritdoc cref="Serialize(GameObject, GameObject.SerializeOptions, SnapshotCapture)"/>
	public static byte[] Serialize( Component component, GameObject.SerializeOptions options )
	{
		var writers = Rent();

		try
		{
			return component.WriteNetworkJson( writers, options ) ? writers.End() : null;
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Exception when writing network json for {component}, serializing it the slow way" );
			return component.Serialize( options ) is { } json ? JsonSerializer.SerializeToUtf8Bytes( json ) : null;
		}
		finally
		{
			writers.InUse = false;
		}
	}
}

public partial class Scene
{
	/// <summary>
	/// <see cref="Serialize"/> for network options, written instead of built.
	/// </summary>
	internal void WriteNetworkJsonScene( NetworkJson.Writers writers, SerializeOptions options )
	{
		var w = writers.Writer;
		w.WriteStartObject();
		w.WriteString( "Type", "Scene" );
		w.WritePropertyName( "Properties" );
		SerializeProperties().WriteTo( w );

		if ( options.SceneForNetwork )
			w.WriteString( "Name", Name );

		w.WriteStartArray( "GameObjects" );

		using ( Push() )
		using ( ActionGraph.PushTarget( NetworkJson.Target ) )
		{
			foreach ( var child in Children )
			{
				if ( child is not null && options.ShouldSave( child ) )
					child.WriteNetworkJsonObject( writers, options );
			}
		}

		w.WriteEndArray();
		w.WriteEndObject();
	}
}

public partial class GameObject
{
	static class NetworkKeys
	{
		internal static readonly JsonEncodedText Id = JsonEncodedText.Encode( JsonKeys.Id );
		internal static readonly JsonEncodedText Version = JsonEncodedText.Encode( JsonKeys.Version );
		internal static readonly JsonEncodedText Flags = JsonEncodedText.Encode( JsonKeys.Flags );
		internal static readonly JsonEncodedText Name = JsonEncodedText.Encode( JsonKeys.Name );
		internal static readonly JsonEncodedText Tags = JsonEncodedText.Encode( JsonKeys.Tags );
		internal static readonly JsonEncodedText Enabled = JsonEncodedText.Encode( JsonKeys.Enabled );
		internal static readonly JsonEncodedText NetworkMode = JsonEncodedText.Encode( JsonKeys.NetworkMode );
		internal static readonly JsonEncodedText NetworkFlags = JsonEncodedText.Encode( JsonKeys.NetworkFlags );
		internal static readonly JsonEncodedText NetworkOrphaned = JsonEncodedText.Encode( JsonKeys.NetworkOrphaned );
		internal static readonly JsonEncodedText AlwaysTransmit = JsonEncodedText.Encode( JsonKeys.AlwaysTransmit );
		internal static readonly JsonEncodedText OwnerTransfer = JsonEncodedText.Encode( JsonKeys.OwnerTransfer );
		internal static readonly JsonEncodedText NetworkedPrefabInstance = JsonEncodedText.Encode( JsonKeys.NetworkedPrefabInstance );
		internal static readonly JsonEncodedText Components = JsonEncodedText.Encode( JsonKeys.Components );
		internal static readonly JsonEncodedText Children = JsonEncodedText.Encode( JsonKeys.Children );
		internal static readonly JsonEncodedText Position = JsonEncodedText.Encode( JsonKeys.Position );
		internal static readonly JsonEncodedText Rotation = JsonEncodedText.Encode( JsonKeys.Rotation );
		internal static readonly JsonEncodedText Scale = JsonEncodedText.Encode( JsonKeys.Scale );
	}

	/// <summary>
	/// <see cref="SerializeStandard"/> for network options, written instead of built.
	/// </summary>
	internal void WriteNetworkJson( NetworkJson.Writers writers, SerializeOptions options )
	{
		// Everything written is in this scene and omits the same target, push them once
		using var sceneScope = Scene.PushScope();
		using var targetScope = ActionGraph.PushTarget( NetworkJson.Target );

		WriteNetworkJsonObject( writers, options );
	}

	/// <summary>
	/// This object, already found to be saved. A subclass may override Serialize, which only the node path runs.
	/// </summary>
	internal void WriteNetworkJsonObject( NetworkJson.Writers writers, SerializeOptions options )
	{
		if ( GetType() != typeof( GameObject ) )
		{
			Serialize( options )?.WriteTo( writers.Writer );
			return;
		}

		var w = writers.Writer;
		w.WriteStartObject();

		w.WriteString( NetworkKeys.Id, Id );
		if ( GameObjectVersion != 0 ) w.WriteNumber( NetworkKeys.Version, GameObjectVersion );
		w.WriteNumber( NetworkKeys.Flags, (long)Flags );
		w.WriteString( NetworkKeys.Name, Name );

		WriteTransform( w );

		w.WriteString( NetworkKeys.Tags, string.Join( ",", Tags.TryGetAll( false ) ) );
		w.WriteBoolean( NetworkKeys.Enabled, Enabled );
		w.WriteNumber( NetworkKeys.NetworkMode, (int)NetworkMode );
		w.WriteNumber( NetworkKeys.NetworkFlags, (int)NetworkFlags );
		w.WriteNumber( NetworkKeys.NetworkOrphaned, (int)NetworkOrphaned );
		w.WriteBoolean( NetworkKeys.AlwaysTransmit, AlwaysTransmit );
		w.WriteNumber( NetworkKeys.OwnerTransfer, (int)OwnerTransfer );

		if ( options.SingleNetworkObject && IsPrefabInstanceRoot )
		{
			w.WriteString( NetworkKeys.NetworkedPrefabInstance, PrefabInstanceSource );
		}

		if ( !options.IgnoreComponents )
		{
			w.WriteStartArray( NetworkKeys.Components );

			foreach ( var component in Components.GetAll() )
			{
				if ( component is null ) continue;

				if ( component is MissingComponent missing )
				{
					missing.GetJson().WriteTo( w );
					continue;
				}

				component.WriteNetworkJsonObject( writers, options );
			}

			w.WriteEndArray();
		}

		if ( !options.IgnoreChildren )
		{
			w.WriteStartArray( NetworkKeys.Children );

			for ( int i = 0; i < Children.Count; i++ )
			{
				var child = Children[i];

				if ( child is null ) continue;
				if ( child.IsDestroyed ) continue;

				bool childIsNetworked = child.IsNetworkRoot || child.NetworkMode == NetworkMode.Object;
				if ( options.SingleNetworkObject && childIsNetworked ) continue;

				if ( !options.ShouldSave( child ) ) continue;

				child.WriteNetworkJsonObject( writers, options );
			}

			w.WriteEndArray();
		}

		w.WriteEndObject();
	}

	void WriteTransform( Utf8JsonWriter w )
	{
		Transform tx;

		if ( Flags.Contains( GameObjectFlags.PhysicsBone ) )
		{
			tx = Parent?.WorldTransform.ToLocal( WorldTransform ) ?? WorldTransform;
		}
		else if ( Flags.Contains( GameObjectFlags.Attachment ) || (Flags.Contains( GameObjectFlags.Bone ) && !Flags.Contains( GameObjectFlags.ProceduralBone )) )
		{
			tx = new Transform( Vector3.Zero, Rotation.Identity, Vector3.One );
		}
		else
		{
			tx = LocalTransform;
		}

		// The vector and rotation == operators use a tolerance. Keep small overrides.
		if ( tx.Position.Equals( Vector3.Zero ) )
			w.WriteString( NetworkKeys.Position, "0,0,0" );
		else
		{
			w.WritePropertyName( NetworkKeys.Position );
			JsonSerializer.Serialize( w, tx.Position, Json.options );
		}

		if ( tx.Rotation.Equals( Rotation.Identity ) )
			w.WriteString( NetworkKeys.Rotation, "0,0,0,1" );
		else
		{
			w.WritePropertyName( NetworkKeys.Rotation );
			JsonSerializer.Serialize( w, tx.Rotation, Json.options );
		}

		if ( tx.Scale.Equals( Vector3.One ) )
			w.WriteString( NetworkKeys.Scale, "1,1,1" );
		else
		{
			w.WritePropertyName( NetworkKeys.Scale );
			JsonSerializer.Serialize( w, tx.Scale, Json.options );
		}
	}
}

public abstract partial class Component
{
	static class NetworkKeys
	{
		internal static readonly JsonEncodedText Type = JsonEncodedText.Encode( JsonKeys.Type );
		internal static readonly JsonEncodedText Id = JsonEncodedText.Encode( JsonKeys.Id );
		internal static readonly JsonEncodedText Enabled = JsonEncodedText.Encode( JsonKeys.Enabled );
		internal static readonly JsonEncodedText Flags = JsonEncodedText.Encode( JsonKeys.Flags );
		internal static readonly JsonEncodedText Snapshot = JsonEncodedText.Encode( JsonKeys.Snapshot );
		internal static readonly JsonEncodedText Version = JsonEncodedText.Encode( JsonKeys.Version );
	}

	/// <summary>
	/// <see cref="Serialize"/> for network options, written instead of built. False when it isn't sent.
	/// </summary>
	internal bool WriteNetworkJson( NetworkJson.Writers writers, GameObject.SerializeOptions options )
	{
		using var sceneScope = Scene.PushScope();
		using var targetScope = ActionGraph.PushTarget( NetworkJson.Target );

		return WriteNetworkJsonObject( writers, options );
	}

	internal bool WriteNetworkJsonObject( NetworkJson.Writers writers, GameObject.SerializeOptions options )
	{
		if ( Flags.Contains( ComponentFlags.NotNetworked ) )
			return false;

		if ( Flags.Contains( ComponentFlags.NotCloned ) )
			return false;

		var t = GlobalContext.Current.TypeLibrary.GetType( GetType() );
		if ( t is null )
		{
			Log.Warning( $"TypeLibrary could not find {GetType()}" );
			return false;
		}

		// Game code, run it before anything is written
		byte[] snapshot = null;
		if ( this is INetworkSnapshot sw )
		{
			var bs = ByteStream.Create( 8 );
			try
			{
				sw.WriteSnapshot( ref bs );
				if ( bs.Length > 0 ) snapshot = bs.ToArray();
			}
			finally
			{
				bs.Dispose();
			}
		}

		var w = writers.Writer;
		var keys = writers.Keys;
		keys.Clear();

		w.WriteStartObject();
		w.WriteString( NetworkKeys.Type, t.SerializedName );
		w.WriteString( NetworkKeys.Id, Id );
		w.WriteBoolean( NetworkKeys.Enabled, Enabled );
		w.WriteNumber( NetworkKeys.Flags, (long)Flags );
		keys.Add( JsonKeys.Type );
		keys.Add( JsonKeys.Id );
		keys.Add( JsonKeys.Enabled );
		keys.Add( JsonKeys.Flags );

		if ( snapshot is not null )
		{
			w.WritePropertyName( NetworkKeys.Snapshot );
			JsonSerializer.Serialize( w, snapshot, Json.options );
			keys.Add( JsonKeys.Snapshot );
		}

		if ( ComponentVersion != 0 )
		{
			w.WriteNumber( NetworkKeys.Version, ComponentVersion );
			keys.Add( JsonKeys.Version );
		}

		var skipNulls = options.SkipNulls;

		foreach ( var member in ReflectionQueryCache.OrderedSerializableMembers( GetType() ) )
		{
			object value;
			Type type;

			if ( member is FieldDescription field )
			{
				value = field.GetValue( this );
				type = field.FieldType;
			}
			else if ( member is PropertyDescription prop )
			{
				value = prop.GetValue( this );
				type = prop.PropertyType;
			}
			else
			{
				continue;
			}

			if ( skipNulls && value is null ) continue;

			// Avoid a separate serializer, scratch buffer and copy for plain scalars.
			// Leave converters and values that can fail on the isolated writer.
			if ( type == typeof( string ) && value is string text && keys.Add( member.Name ) )
			{
				writers.WriteString( member.Name, text );
				continue;
			}
			if ( type == typeof( int ) && keys.Add( member.Name ) )
			{
				w.WriteNumber( member.Name, (int)value );
				continue;
			}
			if ( type == typeof( float ) && value is float f && float.IsFinite( f ) && keys.Add( member.Name ) )
			{
				w.WriteNumber( member.Name, f );
				continue;
			}
			if ( type == typeof( bool ) && keys.Add( member.Name ) )
			{
				w.WriteBoolean( member.Name, (bool)value );
				continue;
			}

			ReadOnlySpan<byte> json;

			try
			{
				json = writers.WriteValue( value, type );
			}
			catch ( System.Exception e )
			{
				Log.Warning( e, $"Error when serializing {this}.{member.Name} ({e.Message})\n{value}" );
				continue;
			}

			// A converter that wrote nothing fails this property on the node path too, not the whole object
			if ( json.IsEmpty )
			{
				Log.Warning( $"Error when serializing {this}.{member.Name} (the converter wrote no value)\n{value}" );
				continue;
			}

			// The node path can't add a key twice either
			if ( !keys.Add( member.Name ) )
			{
				Log.Warning( $"Error when serializing {this}.{member.Name} (An item with the same key has already been added. Key: {member.Name})\n{value}" );
				continue;
			}

			w.WritePropertyName( member.Name );
			w.WriteRawValue( json, skipInputValidation: true );
		}

		w.WriteEndObject();
		return true;
	}
}
