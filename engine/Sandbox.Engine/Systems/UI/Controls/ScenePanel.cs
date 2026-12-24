// Supporting Obsolete paths
#pragma warning disable CS0612
#pragma warning disable CS0618

using Sandbox.Rendering;

namespace Sandbox.UI
{
	/// <summary>
	/// Allows to render a scene world onto a panel.
	/// </summary>
	[Expose]
	[Library( "scene" )]
	public partial class ScenePanel : Panel
	{
		/// <summary>
		/// Shortcut to Camera.World
		/// </summary>
		[Obsolete( "Handling SceneObjects like this manually will be removed soon. Use the actual Scene." )]
		public SceneWorld World
		{
			get => Camera.World;
			set => Camera.World = value;
		}

		/// <summary>
		/// The camera we're going to be using to render
		/// </summary>
		[Obsolete( "Handling SceneObjects like this manually will be removed soon. Use the actual Scene." )]
		public SceneCamera Camera { get; } = new( "Scene Panel" );

		/// <summary>
		/// If enabled, the scene will only render once. That isn't totally accurate though, because we'll
		/// also re-render the scene when the size of the panel changes.
		/// </summary>
		public bool RenderOnce { get; set; }

		/// <summary>
		/// The texture that the panel is rendering to internally. This will change to a different
		/// texture if the panel changes size, so I wouldn't hold onto this object.
		/// </summary>
		public Texture RenderTexture { get; private set; }
		internal object CaptureOwner { get; set; }

		/// <summary>
		/// The Scene this panel renders.
		/// </summary>
		public Scene RenderScene
		{
			get => _renderScene;
			set
			{
				if ( ReferenceEquals( _renderScene, value ) )
					return;

				// Clean up the existing scene if we own it
				if ( _ownsScene && _renderScene.IsValid() )
				{
					_renderScene.Destroy();
				}

				_renderScene = value;
				_ownsScene = false;
			}
		}

		private Scene _renderScene;
		private bool _ownsScene;

		/// <summary>
		/// When false, the panel renders <see cref="RenderScene"/> without ticking it, for an owner that ticks it,
		/// such as an editor scene.
		/// </summary>
		internal bool TickScene { get; set; } = true;

		/// <summary>
		/// Gizmos drawn into this instance render with the scene.
		/// </summary>
		internal Gizmo.Instance GizmoInstance { get; set; }

		public ScenePanel()
		{
			_renderScene = new() { WantsSystemScene = false, IsUnlisted = true };
			_ownsScene = true;

			Camera.FieldOfView = 60;
			Camera.BackgroundColor = Color.Transparent;
			Camera.ZNear = 0.1f;
			Camera.ZFar = 1000.0f;
		}

		/// <summary>
		/// Creates and loads a Scene from a file to render to this panel.
		/// </summary>
		public ScenePanel( string sceneFilename ) : this()
		{
			var options = new SceneLoadOptions { ShowLoadingScreen = false };
			if ( !options.SetScene( sceneFilename ) )
				return;

			RenderScene.Load( options );
		}

		public override void Tick()
		{
			base.Tick();

			var scene = RenderScene;
			if ( !scene.IsValid() )
				return;

			if ( TickScene )
			{
				using ( scene.PushScope() )
				{
					scene.GameTick( RealTime.Delta );
				}
			}

			// Tick callbacks can delete the panel or replace its scene.
			if ( !scene.IsValid || scene != RenderScene ) return;

			if ( Box.RectInner.Size.x <= 0 ) return;
			if ( Box.RectInner.Size.y <= 0 ) return;

			// work out whether we should actually render the scene
			bool shouldRender = shouldRenderNextFrame;
			if ( !RenderOnce ) shouldRender = true;
			if ( RenderTexture == null ) shouldRender = true;

			var oldRt = RenderTexture;
			RenderTexture = Texture.CreateRenderTarget( "__scenePanel", ImageFormat.RGBA8888, Box.RectInner.Size, RenderTexture );
			if ( RenderTexture == null ) return;

			// Texture changed - force an update
			if ( oldRt != RenderTexture )
			{
				Retire( oldRt );
				shouldRender = true;
			}

			if ( shouldRender )
			{
				// reset
				shouldRenderNextFrame = false;
				QueueRender();
			}
		}

		// Panels wanting a render this frame. Rendered together during client output so
		// they join the frame's view bracket instead of each blocking mid UI tick.
		static readonly List<ScenePanel> _pendingRenders = new();
		bool _renderQueued;

		void QueueRender()
		{
			if ( _renderQueued ) return;

			_renderQueued = true;
			_pendingRenders.Add( this );
		}

		/// <summary>
		/// Render every scene panel that queued a render this frame. Called once per frame
		/// during client output.
		/// </summary>
		internal static void RenderPending()
		{
			if ( _pendingRenders.Count == 0 )
				return;

			foreach ( var panel in _pendingRenders )
			{
				panel._renderQueued = false;

				if ( !panel.IsValid() ) continue;
				if ( panel.RenderTexture == null ) continue;

				panel.RenderNow();
			}

			_pendingRenders.Clear();
		}

		void RenderNow()
		{
			if ( Camera.World.IsValid() )
			{
				Camera.RenderToTexture( RenderTexture, null, default );
			}
			else if ( RenderScene.IsValid() && RenderScene.Camera.IsValid() )
			{
				// A UI preview goes without screen-space reflections. Only while it renders here: a camera may show this scene elsewhere too.
				// RenderToTexture skips preparation while Graphics.IsActive (UI draw), so prepare the scene and this camera here.
				var camera = RenderScene.Camera;
				var sceneCamera = camera.SceneCamera;
				var wantedReflections = sceneCamera.WantsScreenSpaceReflections;
				sceneCamera.WantsScreenSpaceReflections = false;

				// The camera draws the active instance's world
				var previousGizmo = Gizmo.Active;
				if ( GizmoInstance is not null ) Gizmo.Active = GizmoInstance;

				try
				{
					RenderScene.PrepareSceneForRendering();
					camera.InitializeRendering();
					camera.RenderToTexture( RenderTexture, new Sandbox.Rendering.ViewSetup { CaptureOwner = CaptureOwner } );
				}
				finally
				{
					Gizmo.Active = previousGizmo;
					sceneCamera.WantsScreenSpaceReflections = wantedReflections;
				}
			}
		}

		/// <summary>
		/// Let go of a target this panel made, replaced (a resize) or with the panel deleted. Disposing invalidates a texture at
		/// once, so it waits for the frame's end, after everything has finished rendering (<see cref="EngineLoop.DisposeAtFrameEnd"/>):
		/// the frame being drawn, on the render thread too, still draws the panel with it.
		/// </summary>
		static void Retire( Texture texture )
		{
			if ( texture is not null ) EngineLoop.DisposeAtFrameEnd( texture );
		}

		internal bool shouldRenderNextFrame = true;

		/// <summary>
		/// Render the panel again next frame. This is meant to be used with RenderOnce, where
		/// you might want to render on demand or only once.
		/// </summary>
		public void RenderNextFrame() => shouldRenderNextFrame = true;

		public override void Delete( bool immediate = false )
		{
			ReleaseRenderResources();

			base.Delete( immediate );
		}

		public override void OnDeleted()
		{
			base.OnDeleted();

			// Deleting a parent only calls OnDeleted on its children, never Delete,
			// so a ScenePanel inside a deleted tree has to release its scene here too.
			ReleaseRenderResources();
			Camera.Dispose();
		}

		void ReleaseRenderResources()
		{
			Retire( RenderTexture );
			RenderTexture = null;

			// Only destroy the scene if we created it ourselves, if the user created it themselves then they should be the one destroying it
			if ( _ownsScene )
			{
				_renderScene?.Destroy();
			}

			_renderScene = null;
		}

		public override void OnDraw( Painter painter )
		{
			if ( Box.RectInner.Size.x <= 0 ) return;
			if ( Box.RectInner.Size.y <= 0 ) return;

			DrawTexture( painter, RenderTexture, Length.Contain );
		}

		internal override bool TryGetDrawKey( out DrawKey key )
		{
			// The scene renders into the same texture every frame, so its contents needn't record again
			key = new DrawKey( RenderTexture, RenderTexture.IsValid() ? RenderTexture.Index : 0, Box.RectInner, default );
			return IsDrawnBy( typeof( ScenePanel ) );
		}

		public override void SetProperty( string name, string value )
		{
			base.SetProperty( name, value );
		}
	}

	namespace Construct
	{
		public static class SceneConstructor
		{
			[Obsolete( "Will be deleted if anyone for some reason still uses this" )]
			public static ScenePanel ScenePanel( this PanelCreator self, SceneWorld world, Vector3 position, Rotation rotation, float fieldOfView, string classname = null )
			{
				var control = self.panel.AddChild<ScenePanel>();
				control.World = world;
				control.Camera.Position = position;
				control.Camera.Rotation = rotation;
				control.Camera.FieldOfView = fieldOfView;

				if ( classname != null )
					control.AddClass( classname );
				return control;
			}
		}
	}
}
