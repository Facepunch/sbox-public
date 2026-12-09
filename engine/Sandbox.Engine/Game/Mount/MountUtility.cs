namespace Sandbox.Mounting;

[Expose]
public static class MountUtility
{
	static readonly Dictionary<string, Texture> _cache = new();
	static readonly List<RenderJob> _jobs = new();
	static readonly HashSet<RenderJob> _activeJobs = new();
	static long _nextJobOrder;

	/// <summary>
	/// Is this a mount:// resource path? Resources behind such a path are provided by a
	/// mounted game and are cached/reused rather than loaded from disk.
	/// </summary>
	public static bool IsMountPath( string path )
	{
		return !string.IsNullOrWhiteSpace( path ) && path.StartsWith( "mount://", StringComparison.Ordinal );
	}

	/// <summary>
	/// Attempt to parse an ident from a mount path
	/// </summary>
	public static bool TryParse( string path, out string ident )
	{
		ident = default;

		if ( !IsMountPath( path ) )
			return false;

		var sourceName = path[8..];
		var i = sourceName.IndexOf( '/' );

		if ( i < 0 )
			return false;

		ident = sourceName[..i];
		return true;
	}

	/// <summary>
	/// Find a ResourceLoader by its mount path.
	/// </summary>
	public static ResourceLoader FindLoader( string loaderPath )
	{
		if ( !IsMountPath( loaderPath ) ) return null;

		var partIndex = loaderPath.IndexOf( '/', 8 );
		if ( partIndex <= 8 ) return null;
		var mountName = loaderPath[8..partIndex];

		var mount = Directory.Get( mountName );
		if ( mount is null ) return null;

		return mount.GetByPath( loaderPath );
	}

	/// <summary>
	/// Create a preview texture for the given resource loader.
	/// </summary>
	[Obsolete( "Use Texture.LoadAsync with a thumb: URL instead." )]
	public static Texture GetPreviewTexture( string loaderPath )
	{
		var loader = FindLoader( loaderPath );
		if ( loader is null ) return null;
		return GetPreviewTexture( loader );
	}

	/// <summary>
	/// Create a preview texture for the given resource loader.
	/// </summary>
	[Obsolete( "Use Texture.LoadAsync with a thumb: URL instead." )]
	public static Texture GetPreviewTexture( ResourceLoader loader )
	{
		Assert.NotNull( loader, "loader was null" );

		var path = loader.Path;

		// In-memory cache
		if ( _cache.TryGetValue( path, out var cached ) )
			return cached;

		var cache = new ThumbnailCache( path );

		// Queue render job
		var job = new RenderJob( path, cache, ++_nextJobOrder );
		_jobs.Add( job );
		_cache[path] = job.Texture;

		return job.Texture;
	}

	internal static void TickPreviewRenders()
	{
		_activeJobs.RemoveWhere( x => x.IsFinished );

		while ( _jobs.Count > 0 && _activeJobs.Count < 2 )
		{
			var job = _jobs.OrderBy( x => x.Texture.LastUsed ).ThenByDescending( x => x.Order ).First();
			_jobs.Remove( job );

			_activeJobs.Add( job );
			job.Start();
		}
	}

	internal static void FlushCache()
	{
		foreach ( var job in _jobs )
			job.Texture.IsLoaded = true;

		_jobs.Clear();
		_activeJobs.Clear();
		_cache.Clear();
	}

	internal static void RemoveCancelledPreview( string path, Texture texture )
	{
		if ( _cache.TryGetValue( path, out var cached ) && ReferenceEquals( cached, texture ) )
			_cache.Remove( path );
	}

	[ConCmd( "mount_generatethumbs", Help = "Generate a thumbnail for all scenes from a mount", Flags = ConVarFlags.Protected )]
	internal static async void GenerateThumbs( string ident )
	{
		var mount = Directory.Get( ident );
		if ( mount is null )
		{
			Log.Error( $"Mount '{ident}' not found" );
			return;
		}

		IEnumerable<ResourceLoader> scenes = mount.GetAll( ResourceType.Scene );
		Log.Info( $"Generating thumbs for {scenes.Count()} scene(s) from {mount.Title}.." );

		foreach ( var sceneLoader in scenes )
		{
			await GenerateMapThumb( sceneLoader );
		}

		Log.Info( "..complete!" );
	}

	[ConCmd( "mount_generatethumb", Help = @"Generate a thumbnail for a mount scene", Flags = ConVarFlags.Protected )]
	internal static async void GenerateMapThumb( string path )
	{
		if ( !path.EndsWith( ".scene", StringComparison.OrdinalIgnoreCase ) )
		{
			path = $"{path}.scene";
		}

		var loader = FindLoader( path );
		if ( loader is null || loader.Type != ResourceType.Scene )
		{
			Log.Error( $"Mount scene not found: '{path}'" );
			return;
		}

		await GenerateMapThumb( loader );
	}

	static async Task<bool> GenerateMapThumb( ResourceLoader sceneLoader )
	{
		var fs = sceneLoader.Mount.ThumbsFileSystem;
		if ( fs is null )
		{
			Log.Error( $"Mount '{sceneLoader.Mount.Ident}' has nowhere to write thumbs" );
			return false;
		}

		SceneFile sceneFile = null;
		var scene = Scene.CreateEditorScene();

		try
		{
			using var scope = scene.Push();

			sceneFile = await sceneLoader.GetOrCreate() as SceneFile;
			if ( sceneFile is null || !scene.Load( sceneFile ) )
			{
				Log.Error( $"Failed to load scene: '{sceneLoader.Path}'" );
				return false;
			}

			await Task.Yield();

			var go = new GameObject( true, "camera" );
			var cc = go.AddComponent<CameraComponent>();
			cc.BackgroundColor = Color.Transparent;
			cc.WorldRotation = new Angles( 20, 180 + 45, 0 );
			cc.FieldOfView = 90.0f;
			cc.ZFar = 100000.0f;
			cc.ZNear = 0.1f;

			if ( scene.FindAllWithTag( "map_preview" ).FirstOrDefault() is { } mapPreview )
			{
				cc.WorldTransform = mapPreview.WorldTransform;
			}
			else if ( scene.GetAllComponents<SpawnPoint>().OrderByDescending( x => x.Priority ).FirstOrDefault()?.GameObject is { } spawnPoint )
			{
				cc.WorldTransform = spawnPoint.WorldTransform with { Position = spawnPoint.WorldPosition + new Vector3( 0, 0, 64 ) };
			}
			else
			{
				Log.Warning( $"No map_preview tag or SpawnPoint found in scene: '{sceneLoader.Path}'.. skipping!" );
				return false;
			}

			byte[] bytes;
			using ( var bitmap = new Bitmap( 1280, 720 ) )
			{
				cc.RenderToBitmap( bitmap );
				bytes = bitmap.ToPng();
			}

			var path = $"{sceneLoader.RelativePath}.png";
			fs.WriteAllBytes( path, bytes );

			Log.Info( $"Written {fs.GetFullPath( path )}" );
		}
		catch ( Exception ex )
		{
			Log.Error( ex, $"Failed to generate thumbnail for scene: '{sceneLoader.Path}'" );
		}
		finally
		{
			sceneFile?.Destroy();
			scene?.Destroy();

			// cleanup before we continue
			GC.Collect();
			GC.WaitForPendingFinalizers();
			MainThread.RunQueues();
		}

		return true;
	}
}

class RenderJob
{
	public string Path { get; }
	public Texture Texture { get; }
	public long Order { get; }

	Task _task;
	readonly ThumbnailCache _cache;
	readonly System.Threading.CancellationToken _cancellation = Engine.GlobalContext.Current.CancellationTokenSource?.Token ?? default;

	public bool IsFinished => _task is null || _task.IsCompleted;

	public RenderJob( string path, ThumbnailCache cache, long order )
	{
		_cache = cache;
		Path = path;
		Order = order;

		using var bitmap = new Bitmap( 256, 256 );
		bitmap.Clear( Color.Transparent );
		Texture = bitmap.ToTexture( true );
		Texture.IsLoaded = false;
	}

	public void Start()
	{
		_task = Run();
	}

	public async Task Run()
	{
		try
		{
			_cancellation.ThrowIfCancellationRequested();
			// Disk reads and decoding must not block a UI lookup either.
			using var cached = await _cache.LoadBitmapAsync();
			_cancellation.ThrowIfCancellationRequested();
			if ( cached is not null )
			{
				Texture.Update( cached );
				return;
			}

			var (icon, complete) = await Model.RenderSpawnIconProbeAsync( Path, cancellation: _cancellation );
			using ( icon )
			{
				_cancellation.ThrowIfCancellationRequested();
				if ( icon is null ) return;

				Texture.Update( icon );
				if ( complete ) await _cache.SaveAsync( icon );
			}
		}
		catch ( OperationCanceledException )
		{
			MountUtility.RemoveCancelledPreview( Path, Texture );
		}
		catch ( Exception e )
		{
			Texture.FailLoading( e );
			Log.Warning( e, $"Couldn't render thumbnail '{Path}'." );
		}
		finally
		{
			Texture.IsLoaded = true;
		}
	}
}
