using Facepunch.ActionGraphs;
using Sandbox.ActionGraphs;
using Sandbox.Engine;
using Sandbox.Internal;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Sandbox;

/// <summary>
/// Assets defined in C# and created through tools.
/// You can define your own <a href="https://sbox.game/dev/doc/assetsresources/custom-assets/">Custom Asset Types</a>.
/// </summary>
[Library]
public abstract partial class GameResource : Resource, ISourceLineProvider
{
	/// <summary>
	/// Allows tools to post process the serialized json object
	/// </summary>
	internal static Action<object, JsonObject> ProcessSerializedObject { get; set; }

	[JsonInclude]
	[JsonPropertyName( "__references" )]
	internal string[] referencedPackages { get; set; }

	/// <summary>
	/// The last saved compiled hash for this file.
	/// </summary>
	private int? _jsonHash;

	/// <summary>
	/// Retry an incomplete load even if only the binary data changes.
	/// </summary>
	private protected void InvalidateLoadHash() => _jsonHash = null;

	/// <summary>
	/// The last saved uncompiled hash for this file. We use this to detect external changes in the editor, it's never serialized.
	/// </summary>
	[Hide, JsonIgnore]
	internal int LastSavedSourceHash { get; set; }

	/// <summary>
	/// When this was last loaded from its compiled file. A compiled file written after that holds a newer version.
	/// </summary>
	[Hide, JsonIgnore]
	internal DateTime LastLoadedTime { get; set; }

	/// <summary>
	/// Re-use ActionGraph instances when deserializing this resource.
	/// </summary>
	[JsonIgnore]
	internal ActionGraphCache ActionGraphCache { get; } = new();

	bool _unsavedChanges;

	/// <summary>
	/// True if this resource has changed but the changes aren't written to disk
	/// </summary>
	[Hide, JsonIgnore]
	public sealed override bool HasUnsavedChanges => _unsavedChanges;

	/// <summary>
	/// Binary data to be written alongside the JSON file.
	/// </summary>
	[Hide, JsonIgnore]
	internal byte[] BinaryData { get; set; }

	/// <summary>
	/// Should be called after the resource has been edited by the inspector
	/// </summary>
	public sealed override void StateHasChanged()
	{
		_unsavedChanges = true;
	}

	/// <summary>
	/// The package this resource was loaded from, if it came from a downloaded/mounted package.
	/// Null for resources that belong to the local/current project.
	/// </summary>
	[Hide, JsonIgnore]
	internal Package Package { get; set; }

	/// <summary>
	/// True if this resource was loaded from a mounted remote (cloud) package rather than the local project.
	/// </summary>
	[Hide, JsonIgnore]
	public bool IsRemote => Package is { IsRemote: true };

	/// <summary>
	/// True if we're waiting for our load to complete
	/// </summary>
	bool _awaitingLoad;

	/// <summary>
	/// True if we're a promise, waiting to finalize the load
	/// </summary>
	internal bool IsPromise => _awaitingLoad;

	/// <summary>
	/// Get a list of packages that are needed to load this asset
	/// </summary>
	public IEnumerable<string> GetReferencedPackages()
	{
		return referencedPackages ?? Array.Empty<string>();
	}

	/// <summary>
	/// Called when the asset is first loaded from disk.
	/// </summary>
	protected virtual void PostLoad()
	{
	}

	internal bool PostLoadInternal()
	{
		_awaitingLoad = false;

		try
		{
			PostLoad();
			return true;
		}
		catch ( System.Exception e )
		{
			Log.Error( e );
			return false;
		}
	}

	/// <summary>
	/// Called when the asset is recompiled/reloaded from disk.
	/// </summary>
	protected virtual void PostReload()
	{
	}

	internal bool PostReloadInternal()
	{
		_awaitingLoad = false;

		try
		{
			PostReload();
			return true;
		}
		catch ( System.Exception e )
		{
			Log.Error( e );
			return false;
		}
	}

	/// <summary>
	/// Fetch a loaded resource, or set up a promise that will get loaded into later. This allows us to
	/// have resources that reference other resources that aren't loaded yet (or are missing).
	/// Mounted references load synchronously instead of creating promises.
	/// </summary>
	internal static GameResource GetPromise( System.Type type, ResourceId id )
	{
		if ( id.IsEmpty ) return default;

		var obj = Game.Resources.Get( type, ref id ) as GameResource;
		if ( obj != null ) return obj;

		if ( Mounting.MountUtility.IsMountPath( id.Path ) )
		{
			if ( !Mounting.Directory.TryLoad( id.Path, out var mounted ) )
				return null;

			if ( mounted is GameResource resource && resource.GetType().IsAssignableTo( type ) )
				return resource;

			Log.Warning( $"Mounted resource '{id.Path}' is not a '{type.FullName}'." );
			return null;
		}

		// create a new instance of the resource type and register it as a promise
		obj = System.Activator.CreateInstance( type ) as GameResource;
		if ( obj is null )
		{
			Log.Warning( $"Failed to create '{type.FullName}'" );
			return default;
		}

		obj.InitPromise( id );

		Game.Resources.Register( obj );
		return obj;
	}

	// LoadGameResource reads the file. A native manifest here would also load and pin every dependency of every registered
	// prefab, outfit, etc. A project registers them all at once, and more than 65535 resources loading at once is fatal in
	// native. WaitForLoadAsync makes a manifest for the tools that need one.
	private void InitPromise( ResourceId id )
	{
		// a GUID-only promise has no path yet, will only become known by something else finding it
		// by GuidIndex and reconciling it (eg. LoadGameResource loading the real file)
		if ( !string.IsNullOrEmpty( id.Path ) )
		{
			ResourcePath = FixPath( id.Path );
			ResourceName = System.IO.Path.GetFileNameWithoutExtension( ResourcePath );
			// Keep this for backwards compat for now
#pragma warning disable CS0618 // Type or member is obsolete
			ResourceId = ResourcePath.FastHash();
#pragma warning restore CS0618 // Type or member is obsolete
			ResourceIdLong = ResourcePath.FastHash64();
		}

		if ( id.Guid is Guid guid && guid != default )
		{
			Game.Resources.AssignGuid( this, guid );
		}

		_awaitingLoad = true;
	}

	/// <summary>
	/// Makes sure all properties are derived properly from filename, and then registered to ResourceLibrary
	/// </summary>
	internal void Register( string filename )
	{
		if ( string.IsNullOrEmpty( filename ) ) return;

		SetResourceIdentity( filename );

		Game.Resources.Register( this );
	}

	Mounting.ResourceLoader _mountLoader;
	GlobalContext _mountContext;

	internal void RegisterMounted( Mounting.ResourceLoader loader )
	{
		Register( loader.Path );
		_mountLoader = loader;
		_mountContext = GlobalContext.Current;
		loader.ShutdownActions += OnMountShutdown;
	}

	void OnMountShutdown()
	{
		using var scope = new GlobalContext.GlobalContextScope( _mountContext );
		DestroyInternal();
	}

	/// <summary>
	/// Loads a game resource by path, including mount:// paths.
	/// </summary>
	/// <remarks>
	/// Uncached mounted resources load synchronously and must be resolved on the main thread.
	/// </remarks>
	public static T Load<T>( string filename ) where T : GameResource
	{
		if ( string.IsNullOrWhiteSpace( filename ) )
			return null;

		if ( ResourceLibrary.TryGet<T>( filename, out var resource ) )
		{
			return resource;
		}

		if ( Mounting.MountUtility.IsMountPath( filename ) )
			return GetPromise( typeof( T ), filename ) as T;

		return null;
	}

	private SerializationOptions _serializationOptions;

	[JsonIgnore, Hide]
	internal SerializationOptions SerializationOptions => _serializationOptions ??= CreateSerializationOptions();

	/// <summary>
	/// Target type used for any action graphs contained in this resource.
	/// Defaults to this resource's type.
	/// </summary>
	[JsonIgnore, Hide]
	protected virtual Type ActionGraphTargetType => ActionGraphTarget?.GetType() ?? GetType();

	/// <summary>
	/// Target instance used for any action graphs contained in this resource.
	/// Defaults to this resource itself.
	/// </summary>
	[JsonIgnore, Hide]
	protected virtual object ActionGraphTarget => this;

	private SerializationOptions CreateSerializationOptions()
	{
		return new(
			Cache: ActionGraphCache,
			WriteCacheReferences: false,
			ForceUpdateCached: true,
			SourceLocation: new GameResourceSourceLocation( this ),
			ImpliedTarget: ActionGraphTargetType is { } targetType
				? InputDefinition.Target( targetType, ActionGraphTarget )
				: null );
	}

	/// <summary>
	/// Pushes a context in which action graphs belonging to this resource can be serialized or deserialized.
	/// </summary>
	protected internal IDisposable PushSerializationScope()
	{
		return ActionGraph.PushSerializationOptions( SerializationOptions );
	}

	/// <summary>
	/// Serialize the current state to a JsonObject
	/// </summary>
	public JsonObject Serialize() => Serialize( forFile: false );

	/// <summary>Serialize to be written to the resource's file, rather than for a copy of it.</summary>
	internal JsonObject SerializeForFile() => Serialize( forFile: true );

	JsonObject Serialize( bool forFile )
	{
		JsonObject jsobj;

		using ( PushSerializationScope() )
		using ( var blobs = BlobDataSerializer.Capture( forFile: forFile ) )
		{
			jsobj = Json.SerializeAsObject( this );
			OnJsonSerialize( jsobj );

			var capturedData = blobs.ToByteArray();
			if ( capturedData != null || BinaryData == null )
			{
				BinaryData = capturedData;
			}
		}

		jsobj["__version"] = ResourceVersion;
		ProcessSerializedObject?.Invoke( this, jsobj );

		return jsobj;
	}

	/// <summary>
	/// called to upgrade a bunch of json to the latest version
	/// </summary>
	/// <param name="node"></param>
	void JsonUpgrade( JsonObject node )
	{
		if ( ResourceVersion == 0 )
			return;

		var serializedVersion = (int)(node["__version"] ?? 0);
		if ( serializedVersion >= ResourceVersion ) return;

		JsonUpgrader.Upgrade( serializedVersion, node, GetType() );
	}

	string ISourcePathProvider.Path => ResourcePath;
	int ISourceLineProvider.Line => 0;

	/// <summary>
	/// The version of the component. Used by <see cref="JsonUpgrader"/>.
	/// </summary>
	[JsonIgnore, Hide] public virtual int ResourceVersion => 0;

	public void LoadFromJson( string json )
	{
		Assert.NotNull( json, "json should not be null" );

		_jsonHash = json.FastHash();

		var docOptions = new JsonDocumentOptions();
		docOptions.MaxDepth = 512;

		var nodeOptions = new JsonNodeOptions();
		nodeOptions.PropertyNameCaseInsensitive = true;

		var node = JsonNode.Parse( json, nodeOptions, docOptions );

		if ( node is not JsonObject jso )
		{
			throw new ArgumentException( "Couldn't load json" );
		}

		jso = WithoutRepeats( jso );

		// Without data, it's searched for in every filesystem, beside the source or in the compiled file. Blob data is only ever
		// read through a "$blob" reference, so without one there's nothing to look for: an empty table skips that search.
		if ( !json.Contains( BlobDataSerializer.ReferenceKey, StringComparison.Ordinal ) )
			BinaryData ??= [];

		using var blobs = BlobDataSerializer.Load( BinaryData, ResourcePath );

		JsonUpgrade( jso );
		jso.Remove( "__version" );

		Deserialize( jso );

		BinaryData = null;
		_awaitingLoad = false;
	}

	/// <summary>
	/// Deserialize values from a JsonObject
	/// </summary>
	public void Deserialize( JsonObject jso )
	{
		using ( PushSerializationScope() )
		{
			OnJsonDeserialize( jso );
			Json.DeserializeToObject( this, jso );
		}
	}

	// A merge can leave a property in a file twice, and then none of them can be read
	private JsonObject WithoutRepeats( JsonObject jso )
	{
		try
		{
			_ = jso.Count;
			return jso;
		}
		catch ( ArgumentException )
		{
			var options = new JsonDocumentOptions { MaxDepth = 512 };
			var last = new JsonObject( jso.Options );
			using var document = JsonDocument.Parse( jso.ToJsonString( new JsonSerializerOptions( JsonSerializerOptions.Default ) { MaxDepth = 512 } ), options );
			foreach ( var property in document.RootElement.EnumerateObject() )
			{
				var value = JsonNode.Parse( property.Value.GetRawText(), jso.Options, options );
				last[property.Name] = last.Remove( property.Name, out var earlier ) ? Repeated( property.Name, earlier, value ) : value;
			}

			return last;
		}
	}

	/// <summary>What to read for a property that's in the file twice. That's the last one, as when reading JSON any other way.</summary>
	private protected virtual JsonNode Repeated( string property, JsonNode earlier, JsonNode last ) => last;

	// Embedded data is part of the payload around it, so it keeps that payload's script mode
	internal void DeserializeEmbedded( JsonObject jso )
	{
		using ( ActionGraph.PushSerializationOptions( SerializationOptions with { DeserializeMode = ActionGraph.SerializationOptions.DeserializeMode } ) )
		{
			jso = WithoutRepeats( jso );
			OnJsonDeserialize( jso );
			Json.DeserializeToObject( this, jso );
		}
	}

	/// <summary>
	/// Called before deserialization, allowing optional state to be reset when its fields are absent.
	/// </summary>
	protected virtual void OnJsonDeserialize( JsonObject node )
	{
	}

	/// <summary>
	/// Copy the serialized state of another resource into this one, including binary blob data.
	/// </summary>
	public void CopyFrom( GameResource source )
	{
		var json = source.Serialize();
		json.Remove( "__version" );

		// Resolve $blob references from the binary data Serialize just captured
		using var blobs = BlobDataSerializer.LoadFromMemory( source.BinaryData );
		Deserialize( json );
	}

	/// <summary>
	/// Called after we serialize, allowing you to store any extra or modify the output.
	/// </summary>
	protected virtual void OnJsonSerialize( JsonObject node )
	{
	}

	internal bool TryLoadFromData( Span<byte> data )
	{
		var json = Game.Resources.ReadCompiledResourceJson( data );
		if ( json is null )
			return false;

		LastLoadedTime = DateTime.UtcNow;

		// Prevent loading the same data twice
		// todo - this should be a CRC on data
		var newHash = json.FastHash();
		if ( newHash == _jsonHash )
			return false;

		// Load binary data from compiled resource binary blobs if present
		BinaryData = Game.Resources.ReadCompiledResourceBlock( BlobDataSerializer.CompiledBlobName, data );

		LoadFromJson( json );
		LoadFromResource( data );
		return true;
	}

	/// <summary>
	/// Whether a source file with this hash was changed outside of the editor since this was last loaded or saved.
	/// </summary>
	internal bool IsExternalSourceChange( int sourceHash ) => LastSavedSourceHash != 0 && sourceHash != LastSavedSourceHash;

	internal virtual bool LoadFromResource( Span<byte> data )
	{
		return false;
	}

	internal virtual bool SaveToDisk( string filename, string jsonString )
	{
		var lastHash = LastSavedSourceHash;
		LastSavedSourceHash = jsonString.FastHash();

		try
		{
			SourceData.Write( filename, jsonString, BinaryData );
		}
		catch
		{
			// Nothing was saved. The data stays for another try
			LastSavedSourceHash = lastHash;
			throw;
		}

		BinaryData = null;
		_unsavedChanges = false;

		IToolsDll.Current?.RunEvent<ResourceLibrary.IEventListener>( i => i.OnSave( this ) );
		return true;
	}

	internal virtual bool CanLoadFromJson()
	{
		return true;
	}

	private bool _destroyed;

	[Hide, JsonIgnore] public sealed override bool IsValid => !_destroyed;

	/// <summary>
	/// Called when this resource is being unloaded.
	/// Clean up any resources owned by this instance here.
	/// </summary>
	protected virtual void OnDestroy()
	{

	}

	internal void DestroyInternal()
	{
		if ( _destroyed ) return;

		_destroyed = true;

		Game.Resources.Unregister( this );

		try
		{
			OnDestroy();
		}
		catch ( Exception ex )
		{
			Log.Warning( ex, $"{ex.GetType().Name} when destroying {ResourcePath}" );
		}
		finally
		{
			if ( _mountLoader is not null )
				_mountLoader.ShutdownActions -= OnMountShutdown;
			_mountLoader = null;
			_mountContext = null;
		}
	}
}
