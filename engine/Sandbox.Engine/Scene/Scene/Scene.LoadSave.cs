using Sandbox.Engine;
using Facepunch.ActionGraphs;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

namespace Sandbox;

public partial class Scene : GameObject
{
	CancellationTokenSource _load;

	/// <summary>
	/// Bumped by each load that replaces the scene, so one still resolving knows a newer one superseded it.
	/// </summary>
	int _loadVersion;

	/// <summary>
	/// The newest load is resolving with the loading screen up.
	/// </summary>
	bool _resolving;

	/// <summary>
	/// The maps loaded into this scene, kept required until a load replaces it or it's destroyed.
	/// </summary>
	readonly List<MapReference> _maps = [];

	void ReleaseMaps()
	{
		foreach ( var map in _maps )
			map.Release();

		_maps.Clear();
	}

	/// <summary>
	/// Blocking immediate load from the provided <see cref="SceneFile"/>. See <see cref="Load(SceneLoadOptions)"/>.
	/// </summary>
	/// <inheritdoc cref="Load(SceneLoadOptions)"/>
	public virtual bool Load( GameResource resource )
	{
		var options = new SceneLoadOptions();
		return resource is SceneFile sf && options.SetScene( sf ) && Load( options );
	}

	/// <summary>
	/// Blocking immediate load by path, or a Workshop item as <c>workshop://{id}</c>. See <see cref="Load(SceneLoadOptions)"/>.
	/// </summary>
	/// <param name="target">What to load, e.g. <c>"maps/world.scene"</c>, <c>"maps/world.vpk"</c> or <c>"workshop://3312345678"</c></param>
	/// <inheritdoc cref="Load(SceneLoadOptions)"/>
	public bool Load( string target )
	{
		var options = new SceneLoadOptions();
		return options.SetScene( target ) && Load( options );
	}

	/// <summary>
	/// Load from the provided <see cref="SceneLoadOptions"/>, blocking until the scene is built.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This only loads the scene locally. To load it for every client in a multiplayer
	/// session, use <see cref="Game.ChangeScene(SceneFile)"/>.
	/// </para>
	/// <para>
	/// The resolving and scene build portion of the load is blocking,
	/// but the loading screen and its tasks (eg <see cref="Component.OnLoad(LoadingContext)"/>) may continue in the background.
	/// </para>
	/// <para>
	/// If you don't need to block, prefer <see cref="BeginLoad(SceneLoadOptions)"/> to start
	/// a load, or <see cref="LoadAsync(SceneLoadOptions, CancellationToken)"/> to await the whole load and its result.
	/// </para>
	/// </remarks>
	/// <returns>False if it failed to build, or a newer load took over.</returns>
	public bool Load( SceneLoadOptions options ) => LoadBlocking( options ) is { IsCanceled: false, Result: true };

	/// <summary>
	/// <see cref="Load(SceneLoadOptions)"/>, returning the load - cancelled if a newer load took over.
	/// </summary>
	internal Task<bool> LoadBlocking( SceneLoadOptions options )
	{
		var load = LoadCore( options, waitUntilComplete: false );
		SyncContext.RunBlocking( (Task)load );
		return load;
	}

	/// <summary>
	/// Start loading a scene, without waiting for it.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This only loads the scene locally. To load it for every client in a multiplayer
	/// session, use <see cref="Game.ChangeScene(SceneFile)"/>.
	/// </para>
	/// <para>
	/// If you need to await the result, see <see cref="LoadAsync(SceneLoadOptions, CancellationToken)"/>.
	/// </para>
	/// </remarks>
	public void BeginLoad( SceneLoadOptions options )
	{
		LoadAsync( options ).ContinueWith( t => Log.Error( t.Exception ), TaskContinuationOptions.OnlyOnFaulted );
	}

	/// <summary>
	/// Load by path, or a Workshop item as <c>workshop://{id}</c>, awaitable until the load is complete.
	/// This will not load the scene for other clients in a multiplayer session, see <see cref="Game.ChangeScene(SceneFile)"/>
	/// </summary>
	/// <param name="target">What to load, e.g. <c>"maps/world.scene"</c>, <c>"maps/world.vpk"</c> or <c>"workshop://3312345678"</c></param>
	/// <param name="token">Cancels the load.</param>
	/// <exception cref="OperationCanceledException">Thrown if the load is interrupted or cancelled.</exception>
	public Task<bool> LoadAsync( string target, CancellationToken token = default )
	{
		var options = new SceneLoadOptions();
		return options.SetScene( target ) ? LoadAsync( options, token ) : Task.FromResult( false );
	}

	/// <summary>
	/// Load from the provided <see cref="SceneLoadOptions"/>, awaitable until the load is complete.
	/// This will not load the scene for other clients in a multiplayer session, see <see cref="Game.ChangeScene(SceneFile)"/>
	/// </summary>
	/// <param name="options">What to load.</param>
	/// <param name="token">Cancels the load.</param>
	/// <exception cref="OperationCanceledException">Thrown if the load is interrupted or cancelled.</exception>
	public Task<bool> LoadAsync( SceneLoadOptions options, CancellationToken token = default ) => LoadCore( options, waitUntilComplete: true, token );

	/// <summary>
	/// Load from the provided file name. See <see cref="Load(string)"/>.
	/// </summary>
	[Obsolete( "Use Load(string) instead" )]
	public bool LoadFromFile( string filename ) => Load( filename );

	async Task<bool> LoadCore( SceneLoadOptions options, bool waitUntilComplete, CancellationToken token = default )
	{
		// A load that replaces the scene supersedes any older one still resolving - additive loads go alongside it
		var replaceExisting = !options.IsAdditive;
		var version = replaceExisting ? ++_loadVersion : _loadVersion;
		bool IsNewest() => !replaceExisting || version == _loadVersion;

		var withLoadingScreen = !IsEditor && options.ShowLoadingScreen;

		var ownBar = false;
		if ( withLoadingScreen )
		{
			LoadingScreen.IsVisible = true;
			LoadingScreen.ShowGame();
			ownBar = LoadProgress.BeginSceneChange();
			_ = MapReference.ShowLoadingTitleAsync( options.Target, IsNewest );
			Sound.StopAll( 0.2f );
		}

		// IsLoading while we resolve - and the system scene, loaded as we build, joins this load rather than finishing on its own
		if ( replaceExisting )
			_resolving = withLoadingScreen;

		try
		{
			SceneLoadOptions.ResolvedTarget target = null;

			try
			{
				if ( withLoadingScreen && waitUntilComplete )
					await LoadingScreen.WaitForIntro( token );

				if ( IsValid && IsNewest() )
				{
					if ( ownBar ) LoadProgress.Stage( "mount" );
					target = await options.ResolveAsync( token );
				}
			}
			catch ( OperationCanceledException ) when ( token.IsCancellationRequested )
			{
				// ends like any load that didn't build, below
			}

			if ( target is null || !target.Scene.IsValid() || !IsValid || !IsNewest() || token.IsCancellationRequested )
			{
				// nothing's using the map we opened for it
				target?.Map.Release();

				// Loading in progress carries on and takes the screen down itself, a newer load owns it now, and an additive load never did
				if ( withLoadingScreen && replaceExisting && IsNewest() && _loadingMainTask is not { IsCompleted: false } )
					LoadingScreen.IsVisible = false;

				if ( !IsValid || !IsNewest() || token.IsCancellationRequested )
					throw new OperationCanceledException( token );

				return false;
			}

			if ( withLoadingScreen && target.Map.Title is { } title )
				LoadingScreen.Title = $"Loading {title}";

			// Only now do we take over from loading in progress
			var cancel = CancellationToken.None;
			if ( replaceExisting )
			{
				// nothing else would take the screen down
				if ( !withLoadingScreen && !IsEditor && _loadingMainTask is { IsCompleted: false } )
					LoadingScreen.IsVisible = false;

				// cancelled by a newer load, or by our caller
				_load?.Cancel();
				_load = CancellationTokenSource.CreateLinkedTokenSource( token );
				cancel = _load.Token;
				_loadingMainTask = default;

				// what the older load was waiting for belongs to the scene we're replacing - this load mustn't wait on it, or fail with it
				_loadingTasks.Clear();
			}

			BuildScene( target, options );

			if ( !withLoadingScreen )
				return true;

			if ( ownBar ) LoadProgress.Stage( "scene" );

			if ( !replaceExisting )
			{
				// joins the loading in progress, or starts its own
				StartLoading();
			}
			else
			{
				_resolving = false;
				_loadingFailure = null;
				_loadingMainTask = FinishLoading( cancel );
			}

			if ( waitUntilComplete )
			{
				try
				{
					// loading only stops between its tasks - we don't wait for that
					await WaitForLoading().WaitAsync( token );
				}
				catch ( OperationCanceledException ) when ( token.IsCancellationRequested )
				{
				}
			}

			// Cancelled by our caller rather than a newer load - nothing else will end the loading
			if ( token.IsCancellationRequested && replaceExisting && IsNewest() )
			{
				_load?.Cancel();
				_loadingMainTask = default;
				LoadingScreen.IsVisible = false;
			}

			if ( !IsValid || cancel.IsCancellationRequested || token.IsCancellationRequested )
				throw new OperationCanceledException( token );

			// without waiting, it finishes in the background - and a task that threw a SceneLoadException means it didn't load
			return !waitUntilComplete || _loadingFailure is null;
		}
		finally
		{
			// a newer load owns it now
			if ( replaceExisting && IsNewest() )
				_resolving = false;
		}
	}

	private void BuildScene( SceneLoadOptions.ResolvedTarget target, SceneLoadOptions options )
	{
		var sceneFile = target.Scene;

		var isSceneChange = !options.IsAdditive && !IsEditor && this == Game.ActiveScene;

		// Changing scene is how a game goes back to its menu
		if ( isSceneChange )
			IGameInstance.Current?.OnSceneChange( sceneFile );

		ProcessDeletes();

		if ( !options.IsAdditive )
		{
			Name = target.Map.Title
				?? target.Map.ShortName
				?? sceneFile.ResourceName
				?? System.IO.Path.GetFileNameWithoutExtension( target.Map.Asset )
				?? Name;

			// The maps the last scene opened go with it
			ReleaseMaps();

			if ( isSceneChange && target.Map.Text is not null )
				Application.Map = target.Map;

			if ( options.DeleteEverything )
			{
				Clear( true );
			}
			else
			{
				// get all the gameobjects that should survive
				var savedObjects = GetAllObjects( false ).Where( x => x.Flags.Contains( GameObjectFlags.DontDestroyOnLoad ) );

				// move only DontDestroyOnLoad roots that are not already under another DontDestroyOnLoad ancestor to the scene root
				foreach ( var saved in savedObjects )
				{
					bool hasSurvivingAncestor = false;
					for ( var parent = saved.Parent; parent != this; parent = parent.Parent )
					{
						if ( parent?.Flags.Contains( GameObjectFlags.DontDestroyOnLoad ) == true )
						{
							hasSurvivingAncestor = true;
							break;
						}
					}

					if ( hasSurvivingAncestor )
						continue;

					saved.SetParent( this );
				}

				Clear( false );
			}

			ProcessDeletes();
			NavMesh.Reset();
			_navMeshLoadPending = !IsEditor && !options.ShowLoadingScreen;

			Lightmap = null;

			if ( HasPhysicsWorld )
			{
				var worldBody = _physicsWorld.Body;
				if ( worldBody.IsValid() && _physicsWorld.BodyCount == 1 && worldBody.ShapeCount == 0 )
				{
					_physicsWorld.Delete();
					_physicsWorld = null;
				}
			}
		}

		// This scene keeps the map it opened required until it's replaced, so clients get it too
		_maps.Add( target.Map );

		RunEvent<ISceneLoadingEvents>( x => x.BeforeLoad( this, options ) );

		if ( !options.IsAdditive )
		{
			Source = sceneFile;

			if ( sceneFile.Id != Guid.Empty && sceneFile.Id != Id )
				Directory.ChangeSceneId( sceneFile.Id );
		}

		if ( isSceneChange && Networking.IsHost )
		{
			RunEvent<ISceneStartup>( x => x.OnHostPreInitialize( sceneFile ) );
		}

		{
			using var optionsScope = ActionGraph.PushSerializationOptions( sceneFile.SerializationOptions with { ForceUpdateCached = IsEditor } );
			using var sceneScope = Push();

			// Depending on if we load a scene from file or from memory, we need to account for that here
			using var blobs = BlobDataSerializer.Load( sceneFile.BinaryData, sceneFile.ResourcePath );
			using var batchGroup = CallbackBatch.Batch();

			if ( IsEditor )
				DeserializeInstances( sceneFile.SceneProperties?[InstancesKey], options.IsAdditive );

			if ( sceneFile.GameObjects is not null )
			{
				foreach ( var json in sceneFile.GameObjects )
				{
					var go = CreateObject( false );
					go.Deserialize( json );
				}
			}

			if ( sceneFile.SceneProperties is not null )
			{
				DeserializeProperties( sceneFile.SceneProperties, options.IsSystemScene, loadInstances: false );
			}

			if ( target.isVPK )
			{
				CreateMapLoader( target.Map.Asset );
			}

			//
			// Let ISceneLoadingEvents add their own tasks
			//
			List<LoadingContext> sceneLoadingTasks = new();
			RunEvent<ISceneLoadingEvents>( x =>
			{
				var context = new LoadingContext();
				context.Task = x.OnLoad( this, options, context );

				sceneLoadingTasks.Add( context );
			} );

			foreach ( var task in sceneLoadingTasks )
			{
				AddLoadingTask( task );
			}

			if ( !IsEditor )
			{
				NetworkSpawnRecursive( null );
			}
		}

		// Now that we're done, add the system scene
		if ( !IsEditor && !options.IsAdditive )
		{
			AddSystemScene();
		}

		if ( !options.IsSystemScene )
		{
			// Now we can signal to GameObjectSystems that we have finished loading.
			// We wrap this in an IsSystemScene check so that it's not called twice
			// for every scene load.
			Signal( GameObjectSystem.Stage.SceneLoaded );
		}

		if ( isSceneChange && Networking.IsHost )
		{
			RunEvent<ISceneStartup>( x => x.OnHostInitialize() );

			if ( !Application.IsDedicatedServer )
			{
				// non-hosts run this from the snapshot
				RunEvent<ISceneStartup>( x => x.OnClientInitialize() );
			}
		}

		// Drop unused definitions, including broken links recovered as ordinary objects.
		InstanceState = IsEditor ? ExportInstanceState( InstanceState.Instances.Keys ) : SceneInstanceState.Empty;

		// The editor's scene has no loading screen to finish (WaitForLoading): compact what its load left once it's drawn
		if ( IsEditor && !options.IsAdditive && this is not PrefabScene ) _ = ClosedGameMemory.CompactAfterLoad( this );
	}

	/// <summary>
	/// Create a new <see cref="MapInstance"/> to load a VPK into this scene.
	/// </summary>
	void CreateMapLoader( string mapName )
	{
		var go = new GameObject( this, false, "Map" );
		go.SetDeterministicId( $"map.{mapName}".ToGuid() );

		var map = go.Components.Create<MapInstance>( false );
		map.MapName = mapName;
		map.NoOrigin = true;
		map.Enabled = true;

		go.Enabled = true;
		go.Components.ForEach( "Loading", true, c => c.OnLoadInternal() );
	}

	public override JsonObject Serialize( SerializeOptions options = null )
	{
		if ( this is PrefabScene )
		{
			return base.Serialize( options );
		}

		var json = new JsonObject
		{
			{ "Type", "Scene" },
			{ "Properties", SerializeProperties() },
		};

		// Clients get the scene's name from the host, since they don't load it themselves - a scene file has its own
		if ( options?.SceneForNetwork == true )
			json.Add( "Name", Name );

		var children = new JsonArray();

		using var sceneScope = Push();

		foreach ( var child in Children )
		{
			var jso = child.Serialize( options );
			if ( jso is null ) continue;

			children.Add( jso );
		}

		json.Add( "GameObjects", children );

		return json;
	}

	internal void Reload()
	{
		var json = Serialize();

		_physicsWorld?.Delete();
		_physicsWorld = null;

		ReloadSystems();
		Deserialize( json );
	}

	public override void Deserialize( JsonObject node, DeserializeOptions option )
	{
		if ( this is PrefabScene )
		{
			base.Deserialize( node, option );
			return;
		}

		ProcessDeletes();
		Clear();

		Lightmap = null;

		if ( node["Name"]?.GetValue<string>() is { } name )
			Name = name;

		if ( node.TryGetPropertyValue( "Properties", out var props ) )
		{
			DeserializeProperties( props.AsObject() );
		}

		using var sceneScope = Push();
		using var batchGroup = CallbackBatch.Batch();

		if ( node["GameObjects"] is JsonArray childArray )
		{
			foreach ( var child in childArray )
			{
				if ( child is not JsonObject jso )
					return;

				var go = new GameObject( false );

				go.Parent = this;
				go.Deserialize( jso, option );
			}
		}
	}

	public JsonObject SerializeProperties()
	{
		var jso = new JsonObject();
		if ( SerializeInstances() is { } instances )
			jso.Add( InstancesKey, instances );

		foreach ( var prop in GlobalContext.Current.TypeLibrary.GetType<Scene>()
			.Properties
			.Where( x => x.HasAttribute<PropertyAttribute>() )
			.OrderBy( x => x.Name ) )
		{
			if ( prop.Name == "Enabled" ) continue;
			if ( prop.Name == "Name" ) continue;
			if ( prop.Name == "Lerp" ) continue;

			jso.Add( prop.Name, JsonValue.Create( prop.GetValue( this ) ) );
		}

		jso.Add( "Metadata", SerializeMetadata() );
		jso.Add( "NavMesh", NavMesh.Serialize() );

		if ( this is not PrefabScene )
		{
			if ( Lightmap is not null ) jso.Add( "Lightmap", Json.SerializeAsObject( Lightmap ) );

			var serializedSystems = SerializeGameObjectSystems();
			if ( serializedSystems is not null )
			{
				jso.Add( "GameObjectSystems", serializedSystems );
			}
		}

		return jso;
	}

	JsonNode SerializeGameObjectSystems()
	{
		// Sorted by type name so the serialized order is stable across saves.
		var systemsToSerialize = new SortedDictionary<string, SortedDictionary<string, object>>( StringComparer.Ordinal );

		foreach ( var system in GetSystems() )
		{
			var systemType = GlobalContext.Current.TypeLibrary.GetType( system.GetType() );
			if ( systemType is null ) continue;

			var systemTypeName = systemType.FullName;
			SortedDictionary<string, object> propertiesToSerialize = null;

			foreach ( var property in systemType.Properties.Where( x => x.HasAttribute<PropertyAttribute>() ) )
			{
				if ( !property.CanWrite ) continue;

				var currentValue = TryGetPreTransientValue( system, property, out var preTransientValue )
					? preTransientValue
					: property.GetValue( system );
				var hasGlobalValue = ProjectSettings.Systems.TryGetPropertyValue( systemType, property, out var globalValue );
				var compareValue = hasGlobalValue ? globalValue : SystemsConfig.GetDefaultValue( property );

				var currentJson = JsonSerializer.SerializeToNode( currentValue, Json.options );
				var compareJson = JsonSerializer.SerializeToNode( compareValue, Json.options );

				// Is this slow?
				if ( !JsonNode.DeepEquals( currentJson, compareJson ) )
				{
					propertiesToSerialize ??= new SortedDictionary<string, object>( StringComparer.Ordinal );
					propertiesToSerialize[property.Name] = currentValue;
				}
			}

			if ( propertiesToSerialize is not null )
			{
				systemsToSerialize[systemTypeName] = propertiesToSerialize;
			}
		}

		return systemsToSerialize.Any() ? JsonSerializer.SerializeToNode( systemsToSerialize, Json.options ) : null;
	}

	JsonObject SerializeMetadata()
	{
		var metadata = new JsonObject();
		foreach ( var c in GetAllComponents<ISceneMetadata>() )
		{
			var data = c.GetMetadata();
			if ( data is null ) continue;

			foreach ( var entry in data )
			{
				metadata[entry.Key] = entry.Value;
			}
		}
		return metadata;
	}

	void DeserializeProperties( JsonObject data, bool isSystemScene = false, bool loadInstances = true )
	{
		if ( IsEditor && !isSystemScene && loadInstances )
			DeserializeInstances( data[InstancesKey] );

		var sceneType = GlobalContext.Current.TypeLibrary.GetType<Scene>();
		Assert.NotNull( sceneType, "Scene type is inaccessible!" );

		foreach ( var prop in sceneType.Properties.Where( x => x.HasAttribute<PropertyAttribute>() ) )
		{
			if ( prop.Name == "Enabled" ) continue;
			if ( prop.Name == "Name" ) continue;
			if ( prop.Name == "Lerp" ) continue;

			if ( !data.TryGetPropertyValue( prop.Name, out JsonNode node ) )
				continue;

			try
			{
				prop.SetValue( this, Json.FromNode( node, prop.PropertyType ) );
			}
			catch ( System.Exception e )
			{
				Log.Warning( e, $"Error when deserializing {this}.{prop.Name} ({e.Message})" );
			}
		}

		//
		// We don't want system scene loads to overwrite the main scene's system properties.
		// System scenes can add GameObjects, but they should not reconfigure systems that
		// already belong to the main scene (same reason NavMesh is guarded below).
		//
		if ( !isSystemScene && data.TryGetPropertyValue( "GameObjectSystems", out var systemOverridesNode ) )
		{
			ApplyGameObjectSystemOverrides( systemOverridesNode );
		}

		//
		// We don't want navmesh to be overwritten by system scene loads
		//
		if ( !isSystemScene )
		{
			NavMesh.Deserialize( data["NavMesh"] as JsonObject );
			BakedLightmap.Deserialize( this, data["Lightmap"] as JsonObject );
		}
	}

	/// <summary>
	/// Create a new SceneFile from this scene, to be written or, with <paramref name="forPlay"/>, only to be loaded.
	/// </summary>
	internal SceneFile CreateSceneFile( bool forPlay = false )
	{
		var a = new SceneFile();
		ToSceneFile( a, forPlay );
		return a;
	}

	/// <summary>
	/// Save the contents of this scene to the SceneFile
	/// </summary>
	internal void ToSceneFile( SceneFile target, bool forPlay = false )
	{
		Assert.IsValid( this );

		target.ActionGraphCache.Clear();

		using var sceneScope = Push();
		using var optionsScope = target.PushSerializationScope();
		using var blobs = BlobDataSerializer.Capture( forFile: true, keepStored: forPlay );

		target.Id = Id;
		// SceneFile consumers, including MapInstance, can deserialize these objects directly.
		target.GameObjects = Children.Select( x => x.Serialize() ).Where( x => x is not null ).ToArray();
		target.SceneProperties = SerializeProperties();
		target.BinaryData = blobs.ToByteArray();
	}
}
