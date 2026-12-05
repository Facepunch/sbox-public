using Sandbox.Engine;
using Facepunch.ActionGraphs;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sandbox;

public partial class Scene : GameObject
{
	/// <summary>
	/// Load from the provided <see cref="SceneFile"/>. This will not load the scene for other clients in a
	/// multiplayer session, you should instead use <see cref="Game.ChangeScene(SceneFile)"/>
	/// if you want to bring other clients.
	/// </summary>
	public virtual bool Load( GameResource resource )
	{
		if ( resource is SceneFile sf )
		{
			var options = new SceneLoadOptions();

			if ( !options.SetScene( sf ) )
				return false;

			return Load( options );
		}

		return false;
	}

	/// <summary>
	/// Load from the provided <see cref="SceneLoadOptions"/>. This will not load the scene for other clients in a
	/// multiplayer session, you should instead use <see cref="Game.ChangeScene(SceneFile)"/>
	/// if you want to bring other clients.
	/// </summary>
	public bool Load( SceneLoadOptions options )
	{
		return Load( options, out _ );
	}

	/// <summary>
	/// Load from the provided <see cref="SceneLoadOptions"/>. This will not load the scene for other clients in a
	/// multiplayer session, you should instead use <see cref="Game.ChangeScene"/>
	/// if you want to bring other clients.
	/// </summary>
	public bool Load( SceneLoadOptions options, out List<GameObject> sceneObjects )
	{
		sceneObjects = [];

		var sceneFile = options.GetSceneFile();

		if ( !sceneFile.IsValid() )
		{
			Log.Error( "No valid Scene was found in SceneLoadOptions." );
			return false;
		}

		// Changing scene is how a game leaves its menu, and goes back to it
		var startingGame = !options.IsAdditive && !options.IsSystemScene && !IsEditor && this == Game.ActiveScene
			&& (IGameInstance.Current?.OnSceneChange( sceneFile ) ?? false);

		if ( sceneFile.ResourceName != null )
		{
			Name = sceneFile.ResourceName;
		}

		ProcessDeletes();

		if ( !options.IsAdditive )
		{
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

		if ( !IsEditor && options.ShowLoadingScreen )
		{
			StartLoading();
			LoadingScreen.IsVisible = true;
			LoadingScreen.Title = "Loading Scene";
		}

		RunEvent<ISceneLoadingEvents>( x => x.BeforeLoad( this, options ) );

		if ( sceneFile.Id != Guid.Empty && sceneFile.Id != Id )
		{
			ForceChangeId( sceneFile.Id );
			Directory.Add( this );
		}

		if ( !options.IsAdditive )
		{
			Source = sceneFile;
		}

		// The game's starting - off its menu scene by now, the same as a game launched without one
		if ( startingGame )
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

					sceneObjects.Add( go );
				}
			}

			if ( sceneFile.SceneProperties is not null )
			{
				DeserializeProperties( sceneFile.SceneProperties, options.IsSystemScene, loadInstances: false );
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

		if ( startingGame )
		{
			RunEvent<ISceneStartup>( x => x.OnHostInitialize() );
			RunEvent<ISceneStartup>( x => x.OnClientInitialize() );
		}

		// Drop unused definitions, including broken links recovered as ordinary objects.
		InstanceState = IsEditor ? ExportInstanceState( InstanceState.Instances.Keys ) : SceneInstanceState.Empty;

		// The editor's scene has no loading screen to finish (WaitForLoading): compact what its load left once it's drawn
		if ( IsEditor && !options.IsAdditive && this is not PrefabScene ) _ = ClosedGameMemory.CompactAfterLoad( this );

		return true;
	}

	/// <summary>
	/// Load from the provided file name. This will not load the scene for other clients in a
	/// multiplayer session, you should instead use <see cref="Game.ChangeScene(SceneFile)"/>
	/// if you want to bring other clients.
	/// </summary>
	public bool LoadFromFile( string filename )
	{
		var options = new SceneLoadOptions();

		if ( !options.SetScene( filename ) )
			return false;

		return Load( options );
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

			// A scene loaded on top of a baked one keeps that bake unless it brings its own
			if ( data["Lightmap"] is JsonObject lightmap && (Lightmap?.Textures is null || lightmap["Textures"] is not null) )
			{
				// Older scenes could store fractional probe spacing.
				if ( lightmap[nameof( BakedLightmap.ProbeSpacing )] is JsonValue spacing && !spacing.TryGetValue<int>( out _ ) )
					lightmap[nameof( BakedLightmap.ProbeSpacing )] = Convert.ToInt32( Json.FromNode<float>( spacing ) );

				Json.DeserializeToObject( Lightmap = new BakedLightmap( this ), lightmap );
			}
		}
	}

	/// <summary>
	/// Create a new SceneFile from this scene
	/// </summary>
	internal SceneFile CreateSceneFile()
	{
		var a = new SceneFile();
		ToSceneFile( a );
		return a;
	}

	/// <summary>
	/// Save the contents of this scene to the SceneFile
	/// </summary>
	internal void ToSceneFile( SceneFile target )
	{
		Assert.IsValid( this );

		target.ActionGraphCache.Clear();

		using var sceneScope = Push();
		using var optionsScope = target.PushSerializationScope();
		using var blobs = BlobDataSerializer.Capture();

		target.Id = Id;
		// SceneFile consumers, including MapInstance, can deserialize these objects directly.
		target.GameObjects = Children.Select( x => x.Serialize() ).Where( x => x is not null ).ToArray();
		target.SceneProperties = SerializeProperties();
		target.BinaryData = blobs.ToByteArray();
	}
}
