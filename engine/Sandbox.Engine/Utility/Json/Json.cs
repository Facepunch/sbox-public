using Facepunch.ActionGraphs;
using Sandbox.ActionGraphs;
using Sandbox.Engine;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Sandbox.Utility;

namespace Sandbox;

/// <summary>
/// A convenience JSON helper that handles <see cref="Resource"/> types for you.
/// </summary>
[Expose]
public static partial class Json
{
	internal static JsonSerializerOptions options
	{
		get
		{
			Bootstrap.AssertTypeLibraryReady();
			return GlobalContext.Current.JsonSerializerOptions;
		}
	}

	static Json()
	{
		Initialize();
	}

	/// <summary>
	/// Should be called on startup and when hotloading. 
	/// The reason for doing on hotloading is to clear all the types in JsonSerializableFactory
	/// </summary>
	internal static void Initialize()
	{
		var context = GlobalContext.Current;
		var typeLibrary = context.TypeLibrary;

		var options = new JsonSerializerOptions( PanelAppJsonContext.WithFallback );
		options.WriteIndented = true;
		options.PropertyNameCaseInsensitive = true;
		options.NumberHandling = JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.AllowNamedFloatingPointLiterals;
		options.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
		options.ReadCommentHandling = JsonCommentHandling.Skip;
		options.MaxDepth = 512;
		options.Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping;

		if ( Application.IsStandalonePanelBuild )
		{
			context.JsonSerializerOptions = options;
			BaseFileSystem.JsonSerializerOptions = options;
			return;
		}

		options.Converters.Add( new JsonStringEnumConverter( null, true ) );
		options.Converters.Add( new BinaryConvert() );

		options.Converters.Add( new JsonConvertFactory() );
		options.Converters.Add( new AnyOfTypeConverterFactory() );
		options.Converters.Add( new InterfaceConverterFactory() );

		if ( typeLibrary is not null )
		{
			options.Converters.Add( new TypeConverter( new TypeLoader( () => typeLibrary ) ) );
		}

		options.AddActionGraphConverters( () =>
			Game.NodeLibrary ?? throw new InvalidOperationException(
				$"{nameof( Game.NodeLibrary )} not set when deserializing." ) );

		for ( int i = 0; i < options.Converters.Count; i++ )
		{
			if ( options.Converters[i] is JsonConverterFactory graphs && graphs.CanConvert( typeof( ActionGraphDelegate<Action> ) ) )
				options.Converters[i] = new TrustedGraphConverterFactory( graphs );
		}

		context.JsonSerializerOptions = options;
		BaseFileSystem.JsonSerializerOptions = options;

		if ( typeLibrary is null ) return;

		// The menu needs metadata for only a fraction of the engine. Let it populate on use.
		// The game warms its options after loading the package and adding its types.
		if ( !Application.IsEditor && !Application.IsStandalone && !Application.IsHeadless && !Application.IsUnitTest )
		{
			StopWarmUp();
			options.MakeReadOnly();
			return;
		}

		PopulateReflectionCache( typeLibrary );
	}

	/// <summary>
	/// Try to deserialize given source to given type.
	/// </summary>
	public static object Deserialize( string source, System.Type t )
	{
		return JsonSerializer.Deserialize( source, t, options );
	}

	/// <summary>
	/// Try to deserialize given source to given type.
	/// </summary>
	public static T Deserialize<T>( string source )
	{
		return JsonSerializer.Deserialize<T>( source, options );
	}

	/// <summary>
	/// Deserialize from a Utf8JsonReader to given type, using our engine specific options.
	/// </summary>
	public static T Deserialize<T>( ref Utf8JsonReader reader )
	{
		return JsonSerializer.Deserialize<T>( ref reader, options );
	}

	/// <summary>
	/// Deserialize from a Utf8JsonReader to given type, using our engine specific options.
	/// </summary>
	public static object Deserialize( ref Utf8JsonReader reader, System.Type t )
	{
		return JsonSerializer.Deserialize( ref reader, t, options );
	}

	/// <summary>
	/// Try to deserialize given source to given type. Return true if it was a success
	/// </summary>
	public static bool TryDeserialize( string source, System.Type t, out object obj )
	{
		obj = default;

		try
		{
			obj = JsonSerializer.Deserialize( source, t, options );
			return true;
		}
		catch
		{
			return false;
		}
	}

	/// <summary>
	/// Try to deserialize given source to given type. Return true if it was a success
	/// </summary>
	public static bool TryDeserialize<T>( string source, out T obj )
	{
		obj = default;

		try
		{
			obj = JsonSerializer.Deserialize<T>( source, options );
			return true;
		}
		catch
		{
			return false;
		}
	}

	/// <summary>
	/// Serialize an object.
	/// </summary>
	public static string Serialize( object source )
	{
		if ( source == null )
			return null;

		return JsonSerializer.Serialize( source, options );
	}

	/// <summary>
	/// Serialize to a Utf8JsonWriter using our engine specific options.
	/// </summary>
	public static void Serialize<T>( Utf8JsonWriter writer, T target )
	{
		JsonSerializer.Serialize( writer, target, options );
	}

	/// <summary>
	/// Serialize to a Utf8JsonWriter using our engine specific options.
	/// </summary>
	public static void Serialize( Utf8JsonWriter writer, object target, Type inputType )
	{
		JsonSerializer.Serialize( writer, target, inputType, options );
	}

	/// <summary>
	/// Parse some Json to a JsonObject
	/// </summary>
	public static JsonObject ParseToJsonObject( string json )
	{
		return ParseToJsonNode( json ) as JsonObject;
	}

	/// <summary>
	/// Parse some Json to a JsonNode
	/// </summary>
	internal static JsonNode ParseToJsonNode( string json )
	{
		var docOptions = new JsonDocumentOptions();
		docOptions.MaxDepth = 512;

		var nodeOptions = new JsonNodeOptions();
		nodeOptions.PropertyNameCaseInsensitive = true;

		return JsonNode.Parse( json, nodeOptions, docOptions );
	}

	/// <summary>
	/// Parse some Json to a JsonNode
	/// </summary>
	public static JsonObject ParseToJsonObject( ref Utf8JsonReader reader )
	{
		var nodeOptions = new JsonNodeOptions();
		nodeOptions.PropertyNameCaseInsensitive = true;

		return JsonNode.Parse( ref reader, nodeOptions ) as JsonObject;
	}

	/// <summary>
	/// Deserialize to this existing object
	/// </summary>
	internal static void DeserializeToObject( object target, string json )
	{
		var node = ParseToJsonObject( json );

		if ( node is JsonObject jso )
		{
			DeserializeToObject( target, jso );
		}
	}

	static readonly ReflectionCache<Type, Dictionary<string, PropertyInfo>> DeserializePropertyCache = new( static t =>
		t.GetProperties( BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic )
			.Where( x => x.CanWrite )
			.Where( x =>
				x.SetMethod!.IsPublic && !x.HasAttribute( typeof( JsonIgnoreAttribute ) ) ||
				x.HasAttribute( typeof( JsonIncludeAttribute ) ) ||
				x.HasAttribute( typeof( PropertyAttribute ) ) )
			.Select( x => (Name: x.GetCustomAttribute<JsonPropertyNameAttribute>() is { } jpna ? jpna.Name : x.Name, Property: x) )
			.DistinctBy( x => x.Name, StringComparer.OrdinalIgnoreCase )
			.ToDictionary( x => x.Name, x => x.Property, StringComparer.OrdinalIgnoreCase ) );

	internal static void DeserializeToObject( object target, JsonObject root ) => DeserializeToObject( target, root, false );

	/// <summary>
	/// Sets <paramref name="target"/>'s properties from <paramref name="root"/>. With <paramref name="ownsRoot"/> (the caller
	/// throws the root away after), a property that holds JSON itself (a <see cref="JsonNode"/> or an array of
	/// <see cref="JsonObject"/>) takes the node out of the root instead of a copy: deserializing one writes it out and parses
	/// it again, which was most of loading a 23 MB scene file.
	/// </summary>
	internal static void DeserializeToObject( object target, JsonObject root, bool ownsRoot )
	{
		if ( target is null )
			return;

		var type = target.GetType();

		var propertyDict = DeserializePropertyCache[type];
		List<(PropertyInfo Property, string Key)> taken = null;

		foreach ( var property in root )
		{
			if ( !propertyDict.TryGetValue( property.Key, out var prop ) )
			{
				//Log.Warning( $"Missing/unknown property {property.Name}" );
				continue;
			}

			// Taken after the loop: the root can't change while it's walked
			if ( ownsRoot && TakesNode( prop.PropertyType, property.Value ) )
			{
				(taken ??= []).Add( (prop, property.Key) );
				continue;
			}

			var parsedValue = property.Value.Deserialize( prop.PropertyType, options );
			prop.SetValue( target, parsedValue );
		}

		if ( taken is null )
			return;

		foreach ( var (prop, key) in taken )
		{
			// Removing it from the root detaches it, so it can go into another node later
			var node = root[key];
			root.Remove( key );
			prop.SetValue( target, TakeNode( prop.PropertyType, node ) );
		}
	}

	/// <summary>
	/// <paramref name="value"/> as parsed JSON holds it (backed by its text), so readers see it as they would in a file: an
	/// <c>int</c> reads as a <c>long</c>, a <see cref="Guid"/> as a string. For upgraders whose output is kept as nodes.
	/// </summary>
	internal static JsonNode Parsed<T>( T value ) => System.Text.Json.JsonSerializer.SerializeToNode( value );

	static bool TakesNode( Type type, JsonNode value )
	{
		if ( value is null ) return false;
		if ( type.IsAssignableFrom( value.GetType() ) ) return typeof( JsonNode ).IsAssignableFrom( type );
		if ( type != typeof( JsonObject[] ) || value is not JsonArray array ) return false;

		foreach ( var item in array )
		{
			if ( item is not (JsonObject or null) ) return false;
		}

		return true;
	}

	static object TakeNode( Type type, JsonNode node )
	{
		if ( type.IsAssignableFrom( node.GetType() ) ) return node;

		var array = (JsonArray)node;
		var items = new JsonObject[array.Count];
		for ( int i = 0; i < items.Length; i++ )
			items[i] = (JsonObject)array[i];

		// Detaches each from the array
		array.Clear();
		return items;
	}

	/// <summary>
	/// Serialize a single object to a JsonNode
	/// </summary>
	public static JsonNode ToNode( object obj )
	{
		return System.Text.Json.JsonSerializer.SerializeToNode( obj, options );
	}

	/// <summary>
	/// Serialize a single object to a JsonNode with the given expected type
	/// </summary>
	public static JsonNode ToNode( object obj, Type type )
	{
		if ( obj is IJsonPopulator jss )
		{
			return jss.Serialize();
		}

		return System.Text.Json.JsonSerializer.SerializeToNode( obj, type, options );
	}

	/// <summary>
	/// Deserialize a single object to a type
	/// </summary>
	public static object FromNode( JsonNode node, Type type )
	{
		if ( node is null ) return default;

		// A parsed value still has its text, read that instead of writing the node out and parsing it again
		if ( node is JsonValue value && value.TryGetValue( out JsonElement element ) )
			return element.Deserialize( type, options );

		return node.Deserialize( type, options );
	}

	/// <summary>
	/// Deserialize a single object to a type
	/// </summary>
	public static T FromNode<T>( JsonNode node )
	{
		if ( node is null ) return default;

		if ( node is JsonValue value && value.TryGetValue( out JsonElement element ) )
			return element.Deserialize<T>( options );

		return node.Deserialize<T>( options );
	}

	/// <summary>
	/// Serialize this object property by property - even if JsonConvert has other plans
	/// </summary>
	internal static JsonObject SerializeAsObject( object target )
	{
		var type = target.GetType();
		var doc = new JsonObject();
		var properties = type.GetProperties( BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic );

		foreach ( var property in properties )
		{
			if ( !property.CanRead ) continue;
			if ( property.GetMethod!.GetParameters().Length > 0 ) continue;
			if ( property.HasAttribute( typeof( JsonIgnoreAttribute ) ) ) continue;
			if ( !property.GetMethod.IsPublic && !property.HasAttribute( typeof( JsonIncludeAttribute ) ) && !property.HasAttribute( typeof( PropertyAttribute ) ) ) continue;

			var value = property.GetValue( target );

			// BinaryBlob types are handled automatically by BinaryBlobJsonConverter
			var node = JsonSerializer.SerializeToNode( value, property.PropertyType, options );

			var propName = property.Name;
			if ( property.GetCustomAttribute<JsonPropertyNameAttribute>() is { } jpna ) propName = jpna.Name;
			doc.Add( propName, node );
		}

		return doc;
	}

	/// <summary>
	/// Deep walk though an entire Json tree, optionally changing values of nodes.
	/// </summary>
	public static JsonNode WalkJsonTree( JsonNode node, Func<string, JsonValue, JsonNode> onValue, Func<string, JsonObject, JsonObject> onObject = null )
	{
		WalkJsonTree( node, onValue, onObject, null );
		return node;
	}

	static void WalkJsonTree( in JsonNode node, in Func<string, JsonValue, JsonNode> onValue, Func<string, JsonObject, JsonObject> onObject, in string keyName )
	{
		if ( node is JsonObject jsonObject )
		{
			if ( onObject is not null )
			{
				var obj = onObject( keyName, jsonObject );

				if ( obj != jsonObject )
				{
					jsonObject.ReplaceWith( obj );
					return;
				}
			}

			foreach ( var entry in jsonObject )
			{
				WalkJsonTree( entry.Value, onValue, onObject, entry.Key );
			}

			return;
		}

		if ( node is JsonArray array )
		{
			for ( int i = 0; i < array.Count; i++ )
			{
				WalkJsonTree( array[i], onValue, onObject );
			}

			return;
		}

		if ( node is JsonValue value )
		{
			var v = onValue( keyName, value );
			if ( v != value )
			{
				value.ReplaceWith( v );
			}
		}
	}

	/// <summary>
	/// When true, attempting to deserialize a Doo or ActionGraph will throw.
	/// </summary>
	[ThreadStatic]
	private static bool scriptDeserializationDisabled;

	/// <summary>
	/// Whether deferred values must be validated before the current untrusted read completes.
	/// </summary>
	internal static bool IsScriptDeserializationDisabled => scriptDeserializationDisabled;

	/// <summary>
	/// Throws if we're in a <see cref="DisableScriptDeserialization"/> block.
	/// </summary>
	internal static void AssertCanDeserializeScripts()
	{
		if ( scriptDeserializationDisabled )
		{
			throw new Exception( "Script deserialization is disabled in this context." );
		}
	}

	/// <summary>
	/// Disables deserializing scripts until the returned <see cref="IDisposable"/> is disposed.
	/// This should wrap any deserialization of payloads from untrusted sources.
	/// </summary>
	internal static ScriptDeserializationScope DisableScriptDeserialization()
	{
		var agScope = ActionGraph.PushSerializationOptions( _scriptsDisabled );
		var prev = scriptDeserializationDisabled;

		scriptDeserializationDisabled = true;

		return new ScriptDeserializationScope( agScope, prev );
	}

	static readonly SerializationOptions _scriptsDisabled = new( DeserializeMode: DeserializeMode.DisabledThrow );

	// For trusted local files, such as a prefab first loaded during an untrusted read
	internal static ScriptDeserializationScope AllowScriptDeserialization()
	{
		var agScope = ActionGraph.PushSerializationOptions( ActionGraph.SerializationOptions with { DeserializeMode = DeserializeMode.Enabled } );
		var prev = scriptDeserializationDisabled;

		scriptDeserializationDisabled = false;

		return new ScriptDeserializationScope( agScope, prev );
	}

	/// <summary>
	/// Returned by <see cref="DisableScriptDeserialization"/>. A struct, it wraps every message from an untrusted sender.
	/// A default instance does nothing.
	/// </summary>
	internal readonly struct ScriptDeserializationScope( IDisposable actionGraphScope, bool previous ) : IDisposable
	{
		public bool IsActive => actionGraphScope is not null;

		public void Dispose()
		{
			if ( actionGraphScope is null )
				return;

			actionGraphScope.Dispose();
			scriptDeserializationDisabled = previous;
		}
	}
}


/// <summary>
/// Objects that need to be deserialized into can implement this interface
/// which allows them to be populated from a JSON object.
/// </summary>
public interface IJsonPopulator
{
	JsonNode Serialize();
	void Deserialize( JsonNode node );
}
