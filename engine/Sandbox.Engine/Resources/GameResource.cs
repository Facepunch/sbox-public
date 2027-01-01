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
	public JsonObject Serialize()
	{
		JsonObject jsobj;

		using ( PushSerializationScope() )
		using ( var blobs = BlobDataSerializer.Capture() )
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
	/// Whether this type's upgraders write only values as parsed JSON holds them (<see cref="Json.Parsed"/>), so a file they
	/// upgraded can keep its nodes. Others' can write values readers only get from parsed text, so those are copied.
	/// </summary>
	internal virtual bool UpgradersWriteParsedValues => false;

	/// <summary>
	/// called to upgrade a bunch of json to the latest version. True when it ran upgraders, which can write values readers
	/// only get as parsed text (an <c>int</c> read as a <c>long</c>).
	/// </summary>
	/// <param name="node"></param>
	bool JsonUpgrade( JsonObject node )
	{
		if ( ResourceVersion == 0 )
			return false;

		var serializedVersion = (int)(node["__version"] ?? 0);
		if ( serializedVersion >= ResourceVersion ) return false;

		JsonUpgrader.Upgrade( serializedVersion, node, GetType() );
		return true;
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

		LoadFromJson( json, json.FastHash(), null );
	}

	/// <summary>
	/// Parses a resource's JSON as <see cref="LoadFromJson(string)"/> does. Safe on any thread.
	/// </summary>
	internal static JsonObject ParseJson( string json )
	{
		var docOptions = new JsonDocumentOptions();
		docOptions.MaxDepth = 512;

		var nodeOptions = new JsonNodeOptions();
		nodeOptions.PropertyNameCaseInsensitive = true;

		return JsonNode.Parse( json, nodeOptions, docOptions ) as JsonObject;
	}

	/// <param name="json">The resource's JSON.</param>
	/// <param name="hash">Its <see cref="StringExtensions.FastHash"/>.</param>
	/// <param name="parsed">It parsed by <see cref="ParseJson"/> already, used once, or null to parse it here.</param>
	void LoadFromJson( string json, int hash, JsonObject parsed )
	{
		_jsonHash = hash;

		if ( (parsed ?? ParseJson( json )) is not JsonObject jso )
		{
			throw new ArgumentException( "Couldn't load json" );
		}

		using var blobs = BlobDataSerializer.Load( BinaryData, ResourcePath );

		var upgraded = JsonUpgrade( jso );
		jso.Remove( "__version" );

		// The parsed root is ours: its JSON-typed values are taken rather than copied, unless upgraders wrote into it
		// (copying turns what they wrote into parsed text, which is what readers expect)
		using ( PushSerializationScope() )
		{
			OnJsonDeserialize( jso );
			Json.DeserializeToObject( this, jso, ownsRoot: !upgraded || UpgradersWriteParsedValues );
		}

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

	// Embedded data is part of the payload around it, so it keeps that payload's script mode
	internal void DeserializeEmbedded( JsonObject jso )
	{
		using ( ActionGraph.PushSerializationOptions( SerializationOptions with { DeserializeMode = ActionGraph.SerializationOptions.DeserializeMode } ) )
		{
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

	/// <param name="data">The compiled resource.</param>
	/// <param name="prepared">Its JSON read and parsed off the main thread, if it was (<see cref="ResourceSystem.PrepareJson"/>).</param>
	internal bool TryLoadFromData( Span<byte> data, ResourceSystem.PreparedJson prepared = null )
	{
		var json = prepared?.Json ?? Game.Resources.ReadCompiledResourceJson( data );
		if ( json is null )
			return false;

		// Prevent loading the same data twice
		// todo - this should be a CRC on data
		var newHash = prepared?.Hash ?? json.FastHash();
		if ( newHash == _jsonHash )
			return false;

		// Load binary data from compiled resource binary blobs if present. Without a compiled block, LoadFromJson
		// searches every filesystem for a "_d" sidecar or the compiled file. Blob data is only ever read through
		// a "$blob" reference, so without one there's nothing to look for: an empty table skips that search.
		BinaryData = prepared is not null ? prepared.Blobs : Game.Resources.ReadCompiledResourceBlock( BlobDataSerializer.CompiledBlobName, data )
			?? (json.Contains( "$blob", StringComparison.Ordinal ) ? null : []);

		LoadFromJson( json, newHash, prepared?.Node );
		LoadFromResource( data );
		return true;
	}

	internal virtual bool LoadFromResource( Span<byte> data )
	{
		return false;
	}

	internal virtual bool SaveToDisk( string filename, string jsonString )
	{
		_unsavedChanges = false;

		LastSavedSourceHash = jsonString.FastHash();
		System.IO.File.WriteAllText( filename, jsonString );

		// Write binary data if present
		if ( BinaryData != null && BinaryData.Length > 0 )
		{
			try
			{
				var blobPath = filename + "_d";
				System.IO.File.WriteAllBytes( blobPath, BinaryData );
			}
			catch ( Exception e )
			{
				Log.Warning( e, $"Failed to write binary data file: {e.Message}" );
			}
			finally
			{
				BinaryData = null;
			}
		}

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
