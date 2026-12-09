/// <summary>
/// Spawns a prefab offered by a scripted entity or a spawnlist.
/// </summary>
public sealed class EntitySpawner : ISpawner
{
	public string DisplayName { get; private set; }
	public string Icon => Path;
	public string Data => Path;
	public BBox Bounds { get; private set; }
	public bool IsReady => ListedPrefab is not null || Entity is not null && Entity.IsMountAvailable
		&& (string.IsNullOrEmpty( Entity.RequiredMount ) || Sandbox.Mounting.Directory.Get( Entity.RequiredMount )?.IsMounted == true);
	public Task<bool> Loading { get; }
	public GameObject Prefab => PrefabFile is not null ? GameObject.GetPrefab( PrefabFile.ResourcePath ) : null;

	EntityPreview _preview;

	internal PrefabFile ListedPrefab { get; }
	PrefabFile PrefabFile => ListedPrefab ?? Entity?.Prefab;

	public ScriptedEntity Entity { get; private set; }
	public string Path { get; }

	internal EntitySpawner( SpawnlistResource.Entry entry )
	{
		ListedPrefab = entry.Prefab;
		Path = ListedPrefab.ResourcePath;
		DisplayName = entry.Title ?? ListedPrefab.ResourceName;
		SetPreview( ListedPrefab.GetScene() );
		Loading = Task.FromResult( true );
	}

	public EntitySpawner( string path )
	{
		Path = path;
		DisplayName = System.IO.Path.GetFileNameWithoutExtension( path );
		Loading = LoadAsync();
	}

	/// <summary>
	/// Wrap an entity that's already loaded.
	/// </summary>
	public EntitySpawner( ScriptedEntity entity )
	{
		Path = entity.ResourcePath;
		Entity = entity;
		DisplayName = entity.Title ?? System.IO.Path.GetFileNameWithoutExtension( Path );
		if ( string.IsNullOrEmpty( entity.RequiredMount ) )
		{
			SetPreview( SceneUtility.GetPrefabScene( entity.Prefab ) );
			Loading = Task.FromResult( true );
		}
		else
		{
			Loading = LoadAsync();
		}
	}

	private async Task<bool> LoadAsync()
	{
		var entity = await ResourceLibrary.LoadAsync<ScriptedEntity>( Path );
		if ( entity is not { IsRemote: false } ) return false;

		Entity = entity;

		if ( !string.IsNullOrEmpty( Entity.RequiredMount ) )
		{
			var mount = await Sandbox.Mounting.Directory.Mount( Entity.RequiredMount );
			if ( mount?.IsMounted != true )
			{
				Log.Warning( $"{Entity.Title} requires '{Entity.RequiredMount}' installed on the host." );
				Entity = null;
				return false;
			}
		}

		DisplayName = Entity.Title ?? DisplayName;
		var prefabScene = SceneUtility.GetPrefabScene( Entity.Prefab );
		SetPreview( prefabScene, await Entity.LoadPreviewModelAsync() );

		return IsReady;
	}

	private void SetPreview( GameObject prefab, Model mountedModel = null )
	{
		_preview = new EntityPreview( prefab, mountedModel );
		Bounds = _preview.Bounds;
	}

	/// <summary>
	/// Get a yaw correction so the longest horizontal axis of the bounds aligns with forward.
	/// </summary>
	private static float GetYawCorrection( BBox bounds )
	{
		var size = bounds.Size;
		return size.x > size.y ? 90f : 0f;
	}

	private static Transform AlignUpright( Transform transform )
	{
		var forward = transform.Rotation.Forward.WithZ( 0 );
		if ( forward.LengthSquared < 0.01f )
			forward = Vector3.Forward;

		transform.Rotation = Rotation.LookAt( forward.Normal, Vector3.Up );
		return transform;
	}

	public void DrawPreview( Transform transform, Material overrideMaterial )
	{
		if ( !IsReady ) return;
		_preview?.Draw( transform, overrideMaterial );
	}

	internal sealed class EntityPreview
	{
		readonly List<(Model Model, Transform Local)> _models = new();
		public BBox Bounds { get; }

		public EntityPreview( GameObject prefab, Model mountedModel = null )
		{
			Bounds = prefab.GetLocalBounds();
			foreach ( var renderer in prefab.GetComponentsInChildren<ModelRenderer>() )
			{
				var local = prefab.WorldTransform.ToLocal( renderer.WorldTransform );
				var model = renderer.Model;
				if ( model is null && mountedModel is not null )
				{
					model = mountedModel;
					mountedModel = null;
					Bounds = model.Bounds.Transform( local );
				}

				if ( model is { IsError: false } )
					_models.Add( (model, local) );
			}

			if ( mountedModel is not null )
			{
				_models.Add( (mountedModel, Transform.Zero) );
				Bounds = mountedModel.Bounds;
			}
		}

		public void Draw( Transform transform, Material material )
		{
			transform = GetPrefabTransform( Bounds, transform );
			var overlay = Game.ActiveScene.DebugOverlay;
			foreach ( var (model, local) in _models )
				overlay.Model( model, transform: transform.ToWorld( local ), materialOveride: material );

			if ( _models.Count == 0 && !Bounds.Size.IsNearlyZero() )
			{
				var box = new Transform( Bounds.Center, Rotation.Identity, Bounds.Size / 50 );
				overlay.Model( Model.Cube, transform: transform.ToWorld( box ), materialOveride: material );
			}
		}
	}

	private static Transform GetPrefabTransform( BBox bounds, Transform transform )
	{
		transform = AlignUpright( transform );
		transform.Position += transform.Up * -bounds.Mins.z;
		transform.Rotation *= Rotation.FromYaw( GetYawCorrection( bounds ) );
		return transform;
	}

	public Task<List<GameObject>> Spawn( Transform transform, Player player ) => Task.FromResult( SpawnPrefab( PrefabFile, Bounds, transform, player ) );

	/// <summary>
	/// Clone an entity prefab standing on the spot, clear of others, with the sandbox's rules: removable, owned by
	/// <paramref name="player"/>, weapons fired through <see cref="WeaponControls"/>, NPCs armed with the player's pick.
	/// </summary>
	internal static List<GameObject> SpawnPrefab( PrefabFile prefab, BBox bounds, Transform transform, Player player )
	{
		transform = GetPrefabTransform( bounds, transform );

		// Nudge to a nearby clear spot so entities don't spawn on top of each other.
		transform = SpawnPlacement.FindSpawnPosition( new[] { transform }, bounds,
			dropToFloor: false, scanRadius: MathF.Max( bounds.Size.x, bounds.Size.y ) );

		var go = GameObject.Clone( prefab, new CloneConfig { Transform = transform, StartEnabled = false } );
		go.Tags.Add( "removable" );

		foreach ( var weapon in go.GetComponentsInChildren<BaseCombatWeapon>( true ) )
			if ( !weapon.IsHeld )
				WeaponControls.Attach( weapon );

		foreach ( var npc in go.GetComponentsInChildren<Sandbox.Npcs.BaseCombatNpc>( true ) )
			npc.ArmWithPicked( player );

		Ownable.Set( go, player.Network.Owner );
		go.NetworkSpawn( true, null );

		return new List<GameObject> { go };
	}

	public void PopulateContextMenu( Sandbox.UI.Menu menu, string ident )
	{
		if ( Prefab?.GetComponent<BaseCombatWeapon>( true ) is not null )
		{
			menu.AddOption( "#spawner.spawn_in_world", "public", () => GameManager.Spawn( ident, null, forceWorld: true ) );
			NpcWeapons.AddOverrideOption( menu, PrefabFile?.ResourcePath );
		}
	}
}
