using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

/// <summary>
/// Payload for spawning a duplicator contraption.
/// </summary>
public sealed class DuplicatorSpawner : ISpawner
{
	public string DisplayName { get; private set; } = "#spawner.duplication";
	public string Icon { get; init; }
	public BBox Bounds => Dupe?.Bounds ?? default;
	public bool IsReady => Dupe is not null && _packagesReady;
	public Task<bool> Loading { get; }

	public string Data => Sandbox.Json.Serialize( new DupeInfo( Icon, Json ) );

	public DuplicationData Dupe { get; private set; }

	public string Json { get; private set; }

	private bool _packagesReady;

	/// <summary>
	/// The building blocks in this dupe, for limits, permissions and prewarming their models.
	/// </summary>
	public BuilderDupe.Contents BuilderBlocks => _builderBlocks ??= ReadObjects( BuilderDupe.Read );
	private BuilderDupe.Contents _builderBlocks;
	private (BuilderShapeKey Key, BBox Bounds)?[] _previewBlocks;
	private ObjectInspection _inspection;
	internal LimitsSystem.DupeLimitCounts LimitCounts { get; set; }

	internal IDisposable InspectSerializedObjects()
	{
		if ( Json is null || _inspection is not null ) return null;

		var inspection = new ObjectInspection( this );
		return Interlocked.CompareExchange( ref _inspection, inspection, null ) is null ? inspection : null;
	}

	private sealed class ObjectInspection : IDisposable
	{
		private readonly DuplicatorSpawner _owner;
		private JsonDocument _document;
		public int ThreadId { get; }
		public JsonElement Objects => GetObjectArray( _document ??= JsonDocument.Parse( _owner.Json ) );

		public ObjectInspection( DuplicatorSpawner owner )
		{
			_owner = owner;
			ThreadId = Environment.CurrentManagedThreadId;
		}

		public void Dispose()
		{
			if ( Interlocked.CompareExchange( ref _owner._inspection, null, this ) == this )
				_document?.Dispose();
		}
	}

	/// <summary>
	/// Read the dupe's objects from its JSON text. Reading <see cref="Dupe"/> itself would create a node for every value
	/// in it, which a big dupe feels, and the copy that gets spawned would have to copy all of those too.
	/// </summary>
	public T ReadObjects<T>( Func<JsonElement, T> read )
	{
		if ( _inspection is { } inspection && inspection.ThreadId == Environment.CurrentManagedThreadId )
			return read( inspection.Objects );

		using var document = JsonDocument.Parse( Json ?? Sandbox.Json.Serialize( Dupe ) );
		return read( GetObjectArray( document ) );
	}

	private static JsonElement GetObjectArray( JsonDocument document )
		=> document.RootElement.TryGetProperty( nameof( DuplicationData.Objects ), out var objects ) ? objects : default;

	public DuplicatorSpawner( DuplicationData dupe, string json, string name = null, string icon = null )
	{
		Dupe = dupe;
		Json = json;
		Icon = icon;
		DisplayName = LocalizedText.Literal( name ) ?? "#spawner.duplication";
		Loading = InstallPackages();
	}

	/// <summary>
	/// Create a duplicator spawner from a storage or workshop ident.
	/// Resolution and package installation happen asynchronously via <see cref="ISpawner.Loading"/>.
	/// </summary>
	public DuplicatorSpawner( string id, string source )
	{
		Loading = ResolveAndLoad( id, source );
	}

	private async Task<bool> ResolveAndLoad( string id, string source )
	{
		if ( !ulong.TryParse( id, out var fileId ) )
			return false;

		string json;
		string name = null;

		if ( source == "workshop" )
		{
			var query = new Storage.Query { FileIds = [fileId] };

			var result = await query.Run();
			var item = result.Items?.FirstOrDefault();
			if ( item is null ) return false;

			var installed = await item.Install();
			if ( installed is null ) return false;

			json = await installed.Files.ReadAllTextAsync( "/dupe.json" );
			name = item.Title;
		}
		else
		{
			var entry = Storage.GetAll( "dupe" ).FirstOrDefault( x => x.Id.ToString() == fileId.ToString() );
			if ( entry is null ) return false;

			json = await entry.Files.ReadAllTextAsync( "/dupe.json" );
			name = entry.GetMeta<string>( "name" );
		}

		var storedDupe = await GameTask.RunInThreadAsync( () => Sandbox.Json.Deserialize<StoredDuplication>( json ) );
		Dupe = storedDupe?.Resolve();
		Json = json;
		DisplayName = LocalizedText.Literal( name ) ?? "#spawner.duplication";

		return await InstallPackages();
	}

	/// <summary>
	/// Create from raw dupe JSON (e.g. from a storage entry). No icon.
	/// </summary>
	public static DuplicatorSpawner FromJson( string json, string name = null, string icon = null )
	{
		var dupe = Sandbox.Json.Deserialize<DuplicationData>( json );
		return new DuplicatorSpawner( dupe, json, name, icon );
	}

	/// <summary>
	/// Creates a duplicator spawner from the serialized data string. This is what gets synced to clients, so it includes the icon and raw JSON.
	/// </summary>
	/// <param name="data"></param>
	/// <returns></returns>
	public static DuplicatorSpawner FromData( string data )
	{
		var payload = Sandbox.Json.Deserialize<DupeInfo>( data );
		var dupe = Sandbox.Json.Deserialize<DuplicationData>( payload.Json );
		return new DuplicatorSpawner( dupe, payload.Json, icon: payload.Icon );
	}

	// Keep model references as data until the load resumes on the main thread.
	private sealed record StoredDuplication( JsonArray Objects, BBox Bounds, List<StoredPreviewModel> PreviewModels, List<string> Packages )
	{
		public DuplicationData Resolve() => new()
		{
			Objects = Objects,
			Bounds = Bounds,
			PreviewModels = ResolvePreviewModels(),
			Packages = Packages
		};

		private List<DuplicationData.PreviewModel> ResolvePreviewModels()
		{
			if ( PreviewModels is null )
				return null;

			Dictionary<string, Model> modelsByPath = null;
			var previews = new List<DuplicationData.PreviewModel>( PreviewModels.Count );
			foreach ( var preview in PreviewModels )
			{
				Model model;
				if ( preview.Model is JsonValue value && value.TryGetValue<string>( out var path ) && path is not null )
				{
					modelsByPath ??= new( StringComparer.Ordinal );
					if ( !modelsByPath.TryGetValue( path, out model ) )
					{
						model = Sandbox.Json.FromNode<Model>( preview.Model );
						if ( model is { IsError: false } )
							modelsByPath.Add( path, model );
					}
				}
				else
				{
					model = Sandbox.Json.FromNode<Model>( preview.Model );
				}

				previews.Add( new( model, preview.Transform, preview.Bones, preview.Bounds, preview.Builder ) );
			}

			return previews;
		}
	}

	private record struct StoredPreviewModel( JsonNode Model, Transform Transform, Transform[] Bones, BBox Bounds, BuilderRecipe Builder = null );

	private record DupeInfo( string Icon, string Json );

	private async Task<bool> InstallPackages()
	{
		if ( Dupe?.Packages is null || Dupe.Packages.Count == 0 )
		{
			_packagesReady = true;
			return true;
		}

		foreach ( var pkg in Dupe.Packages )
		{
			if ( Cloud.IsInstalled( pkg ) )
				continue;

			await Cloud.Load( pkg );
		}

		_packagesReady = true;
		return true;
	}

	/// <summary>
	/// Draws the duplication ghost, using a separate blueprint material for models that have not loaded yet.
	/// </summary>
	public void DrawPreview( Transform transform, Material overrideMaterial )
	{
		if ( Dupe?.PreviewModels is null ) return;

		if ( _previewBlocks?.Length != Dupe.PreviewModels.Count )
		{
			_previewBlocks = new (BuilderShapeKey, BBox)?[Dupe.PreviewModels.Count];
			for ( int i = 0; i < _previewBlocks.Length; i++ )
				_previewBlocks[i] = GetPreviewBlock( Dupe.PreviewModels[i].Builder );
		}

		for ( int i = 0; i < Dupe.PreviewModels.Count; i++ )
		{
			var model = Dupe.PreviewModels[i];
			if ( model.Builder is not null )
			{
				if ( _previewBlocks[i] is { } block ) DrawBuilderPreview( block.Key, block.Bounds, transform.ToWorld( model.Transform ), overrideMaterial );
				continue;
			}

			if ( model.Model is null )
				continue;

			if ( model.Model.IsError )
			{
				var bounds = model.Bounds;
				if ( bounds.Size.IsNearlyZero() ) continue;

				var t = transform.ToWorld( model.Transform );
				t = new Transform( t.PointToWorld( bounds.Center ), t.Rotation, t.Scale * (bounds.Size / 50) );

				var downloadingMaterial = Material.Load( "materials/effects/duplicator_override_downloading.vmat" );
				Game.ActiveScene.DebugOverlay.Model( Model.Cube, transform: t, overlay: false, materialOveride: downloadingMaterial );
			}
			else
			{
				Game.ActiveScene.DebugOverlay.Model( model.Model, transform: transform.ToWorld( model.Transform ), overlay: false, materialOveride: overrideMaterial, localBoneTransforms: model.Bones );
			}
		}
	}

	private static (BuilderShapeKey, BBox)? GetPreviewBlock( BuilderRecipe recipe )
	{
		if ( recipe is null || !recipe.TryGetKey( out var key ) ) return null;
		return (key, BuilderShapes.Get( key.Shape )?.GetBounds( key ) ?? BBox.FromPositionAndSize( Vector3.Zero, key.Size ));
	}

	private static void DrawBuilderPreview( BuilderShapeKey key, BBox bounds, Transform transform, Material overrideMaterial )
	{
		if ( BuilderModelCache.TryGet( key, out var built ) )
		{
			Game.ActiveScene.DebugOverlay.Model( built, transform: transform, overlay: false, materialOveride: overrideMaterial );
			return;
		}

		BuilderBuildQueue.Current?.Enqueue( key );

		var box = new Transform( transform.PointToWorld( bounds.Center ), transform.Rotation, transform.Scale * (bounds.Size / 50) );
		var downloadingMaterial = Material.Load( "materials/effects/duplicator_override_downloading.vmat" );
		Game.ActiveScene.DebugOverlay.Model( Model.Cube, transform: box, overlay: false, materialOveride: downloadingMaterial );
	}

	// Parsed scalar nodes can deserialize from their existing JSON text without writing it again.
	private static T ReadTransformValue<T>( JsonNode node, T fallback )
	{
		if ( node is null ) return fallback;
		if ( node is JsonValue value && value.TryGetValue( out JsonElement element ) )
			return element.Deserialize<T>();
		return node.Deserialize<T>();
	}

	// IsValid stays true until queued destruction is processed, including during spawn callbacks.
	internal static bool IsSpawnContextValid( Scene scene, Player player, Connection owner )
		=> scene.IsValid() && !scene.IsDestroyed && Game.ActiveScene == scene
			&& player.IsValid() && !player.GameObject.IsDestroyed && player.Scene == scene
			&& owner is not null && player.Network.Owner == owner;

	// A pasted wire or joint could otherwise reach into objects the paster doesn't own
	internal static void DropOutsideReferences( JsonNode json, HashSet<Guid> own, Scene scene )
	{
		var outside = new List<JsonValue>();
		CollectOutside( json, own, scene, outside );

		foreach ( var value in outside )
			value.ReplaceWith( Guid.Empty );
	}

	static void CollectOutside( JsonNode node, HashSet<Guid> own, Scene scene, List<JsonValue> outside )
	{
		switch ( node )
		{
			case JsonObject obj:
				foreach ( var (key, child) in obj )
				{
					// A prefab instance patch addresses the prefab's own objects by IdValue, never ours to drop
					if ( key == "IdValue" ) continue;
					CollectOutside( child, own, scene, outside );
				}
				break;
			case JsonArray array:
				foreach ( var child in array ) CollectOutside( child, own, scene, outside );
				break;
			case JsonValue value when value.TryGetValue<Guid>( out var id ) && id != Guid.Empty && !own.Contains( id ):
				// The directory also finds objects in cached prefab scenes, which aren't anyone's to reach into
				if ( scene.Directory.FindByGuid( id )?.Scene == scene || scene.Directory.FindComponentByGuid( id )?.Scene == scene )
					outside.Add( value );
				break;
		}
	}

	public async Task<List<GameObject>> Spawn( Transform transform, Player player )
	{
		var scene = Game.ActiveScene;
		var owner = player.IsValid() ? player.Network.Owner : null;
		if ( !IsSpawnContextValid( scene, player, owner ) ) return new List<GameObject>();

		if ( BuilderBlocks.Keys.Count > 0 && BuilderBuildQueue.Current is { } queue )
		{
			if ( !await queue.Prewarm( BuilderBlocks.Keys ) ) return new List<GameObject>();
			if ( !IsSpawnContextValid( scene, player, owner ) ) return new List<GameObject>();

			if ( !BuilderPolicy.CanBuild( owner ) ) return new List<GameObject>();
			if ( LimitsSystem.Get( scene ) is { } limits && !limits.CheckDupeLimits( owner, this ) ) return new List<GameObject>();
		}

		// Only the objects are copied: that shares their parsed text until something reads them
		var objects = Dupe.Objects.DeepClone().AsArray();
		var ids = SceneUtility.MakeIdGuidsUnique( new JsonObject { [nameof( DuplicationData.Objects )] = objects } );
		DropOutsideReferences( objects, ids.Values.ToHashSet(), scene );

		var results = new List<GameObject>();
		var completed = false;

		try
		{
			using ( scene.BatchGroup() )
			{
				foreach ( var entry in objects )
				{
					if ( entry is not JsonObject obj )
						continue;

					if ( !IsSpawnContextValid( scene, player, owner ) ) return new List<GameObject>();

					var position = ReadTransformValue( entry["Position"], default( Vector3 ) );
					var rotation = ReadTransformValue( entry["Rotation"], Rotation.Identity );
					var scale = ReadTransformValue( entry["Scale"], Vector3.One );

					var world = transform.ToWorld( new Transform( position, rotation ) );
					world.Scale = scale;

					var go = new GameObject( scene, false );
					results.Add( go );
					go.Deserialize( obj, new GameObject.DeserializeOptions { TransformOverride = world, DisableScripts = true } );

					if ( !IsSpawnContextValid( scene, player, owner ) ) return new List<GameObject>();
					if ( !go.IsValid() || go.IsDestroyed ) continue;

					Ownable.Set( go, owner );

					// Constraints can have their own owner, which takes priority over the root.
					foreach ( var child in go.GetComponentsInChildren<Ownable>( includeDisabled: true, includeSelf: false ) )
						child.Owner = owner;

					go.NetworkSpawn( true, null );
				}
			}

			// Enable and network callbacks can run as the batch is disposed, after the last root.
			if ( !IsSpawnContextValid( scene, player, owner ) ) return new List<GameObject>();
			if ( BuilderBlocks.Count > 0 )
				LimitsSystem.Get( scene )?.TrackNow( owner, results );

			completed = true;
			return results;
		}
		finally
		{
			// An interrupted paste owns its partial results, including a root whose Deserialize failed.
			if ( !completed )
				foreach ( var go in results )
					if ( go.IsValid() && !go.IsDestroyed ) go.Destroy();
		}
	}
}
