namespace Sandbox.Mounting;

/// <summary>
/// Base class for a mount loader that produces a <see cref="SceneFile"/> built in code.
/// Override <see cref="BuildScene"/> and create GameObjects - they become part of the
/// mounted scene. Registration and teardown are handled for you.
/// </summary>
[Expose]
public abstract class SceneLoader<T> : ResourceLoader<T>, IThumbnailProvider, ITitleProvider where T : BaseGameMount
{
	/// <summary>
	/// The scene's display title, shown beside its file name in map pickers. Null to show only the file name.
	/// </summary>
	public virtual string Title => null;

	public Texture Thumbnail
	{
		get
		{
			if ( !_thumbnail.IsValid() )
			{
				_thumbnail = GetThumbnail()
					?? Texture.Load( $"thumb:{Path}", false )
					?? Texture.Invalid;
			}

			if ( ReferenceEquals( _thumbnail, Texture.Invalid ) )
				return null;

			return _thumbnail;
		}
	}

	SceneFile _scene;
	Texture _thumbnail;

	protected sealed override object Load()
	{
		var scene = new Scene( false, false );
		scene.SetDeterministicId( (Path ?? string.Empty).ToGuid() );

		// temp: generate a navmesh with default agent settings until we work out a better way
		scene.NavMesh.IsEnabled = true;
		scene.NavMesh.GenerateLinks = true;

		SceneFile file = null;
		try
		{
			using ( scene.Push() )
			// Finish build callbacks before destroying the temporary scene.
			using ( CallbackBatch.Isolated() )
			{
				BuildScene();
			}

			file = GetOrRegister( Path );
			file.OnDestroyed = OnSceneUnloaded;
			_scene = file;
			scene.ToSceneFile( file );
			scene.Destroy();

			file.PostLoadInternal();

			return file;
		}
		catch
		{
			if ( scene.IsValid() )
				scene.Destroy();

			// Destroying the registration calls OnSceneUnloaded
			if ( file is null )
				OnSceneUnloaded();
			else
				file.DestroyInternal();
			throw;
		}
	}

	/// <summary>
	/// Build the scene contents. Any GameObjects created here become part of the mounted scene.
	/// </summary>
	protected abstract void BuildScene();

	/// <summary>
	/// Load or create the thumbnail image for this scene, the result is cached.
	/// </summary>
	protected virtual Texture GetThumbnail() { return null; }

	/// <summary>
	/// Called when the built scene is destroyed or its build failed, the next load builds it again.
	/// Release anything kept alive for it here.
	/// </summary>
	protected virtual void OnSceneUnloaded() { }

	/// <summary>
	/// Every live scene, editor scenes included, to check whether something is still in use before releasing it.
	/// </summary>
	protected static IEnumerable<Scene> LiveScenes => Scene.AllLive;

	/// <summary>
	/// Release loader resources when the mount shuts down, even if only a child was requested
	/// and no scene was built. Use OnSceneUnloaded for resources owned by a single build.
	/// </summary>
	protected virtual void OnShutdown() { }

	protected sealed override void Shutdown()
	{
		try
		{
			_scene?.DestroyInternal();
			_scene = null;

			if ( !ReferenceEquals( _thumbnail, Texture.Invalid ) )
				_thumbnail?.Destroy();
			_thumbnail = null;
		}
		finally
		{
			OnShutdown();
		}
	}

	static SceneFile GetOrRegister( string path )
	{
		var resourcePath = path ?? string.Empty;
		var fixedPath = Resource.FixPath( resourcePath );

		var scene = Game.Resources.GetByIdLong<SceneFile>( fixedPath.FastHash64() );
		if ( scene.IsValid() )
			return scene;

		scene = new SceneFile();
		scene.Register( resourcePath );
		return scene;
	}
}
