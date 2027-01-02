using Sandbox.Tasks;
using Sandbox.Utility;
using static Sandbox.Component;

namespace Sandbox;

public partial class Scene : GameObject, IFrameStageSource
{
	FixedUpdate fixedUpdate = new FixedUpdate();
	public bool IsFixedUpdate { get; private set; }

	public float FixedDelta => (float)fixedUpdate.Delta;

	internal double FixedTime => fixedUpdate.StepTime;

	[Obsolete( "Moved to Sandbox.ProjectSettings.PhysicsSettings" )] public float FixedUpdateFrequency { get; set; } = 50.0f;
	[Obsolete( "Moved to Sandbox.ProjectSettings.PhysicsSettings" )] public int MaxFixedUpdates { get; set; } = 5;
	[Obsolete( "Moved to Sandbox.ProjectSettings.PhysicsSettings" )] public int PhysicsSubSteps { get; set; }
	[Obsolete( "Unused. Animation is always threaded." )] public bool ThreadedAnimation { get; set; } = true;
	[Obsolete( "Moved to Sandbox.ProjectSettings.PhysicsSettings" )] public bool UseFixedUpdate { get; set; }

	[Property, Range( 0, 1 )] public float TimeScale { get; set; } = 1.0f;

	/// <summary>
	/// The update loop will turn certain settings on
	/// Here we turn them to their defaults.
	/// </summary>
	void PreTickReset()
	{
		// Forward our preference to the Scene's PhysicsWorld
		// Access the backing fields - ticking shouldn't force these worlds to exist
		if ( _physicsWorld.IsValid() )
		{
			_physicsWorld.SubSteps = Sandbox.ProjectSettings.Physics.SubSteps;
		}

		if ( _sceneWorld is not null )
		{
			_sceneWorld.GradientFog.Enabled = false;
		}
	}

	double estimatedServerTime;

	/// <summary>
	/// Update the current time from the host
	/// </summary>
	internal void UpdateTimeFromHost( double time )
	{
		estimatedServerTime = time;

		if ( TimeNow == 0f )
		{
			TimeNow = time;
		}
	}

	internal double TimeNow { get; private set; }
	internal double TimeDelta { get; private set; } = 0.1;

	public void EditorTick( float timeNow, float timeDelta )
	{
		using var cpu = CpuEditorTick.Start();
		// Only tick here if we're an editor scene
		// The game will tick a game scene!
		if ( !IsEditor || !IsValid || IsSuspended )
			return;

		TimeNow = timeNow;
		TimeDelta = timeDelta;

		using var timeScope = Time.PushScope( TimeNow, TimeDelta );
		using var gizmoScope = gizmoInstance.PushScope();

		_hasTicked = true;

		using ( PerformanceStats.Timings.Async.Scope() )
		{
			SyncContext.FrameStage.Update.Trigger( this, ownOnly: true );
		}

		// A frame continuation can destroy the scene we're ticking.
		if ( !IsValid )
			return;

		SharedTick();

		if ( !IsValid )
			return;

		using ( PerformanceStats.Timings.NavMesh.Scope() )
		{
			Nav_Update();
		}
	}

	public void EditorDraw()
	{
		DebugDraw();
		DrawGizmos();
	}

	/// <summary>
	/// Run OnStart on all components that haven't had OnStart called yet
	/// </summary>
	internal void RunPendingStarts()
	{
		using var cpu = CpuPendingStarts.Start();
		foreach ( var c in pendingStartComponents.EnumerateLocked() )
		{
			if ( !c.IsValid() )
				continue;

			c.InternalOnStart();
		}
	}

	internal void InternalUpdate()
	{
		RunPendingStarts();

		using ( CpuSignalInterpolation.Start() ) Signal( GameObjectSystem.Stage.Interpolation );

		if ( Profiler.ScopesActive ) TickComponentsProfiled( updateComponents, TickPhase.Update );
		else foreach ( var c in updateComponents.EnumerateLocked( true ) ) c.InternalUpdate();
	}

	List<CameraComponent> _cameraViewScratch = new();
	List<ICameraModifier> _cameraModifierScratch = new();

	/// <summary>
	/// Composes every enabled camera's view - the one point in the frame where the camera moves.
	/// Runs after Update and bone merging, before PreRender.
	/// </summary>
	void UpdateCameraViews()
	{
		using var cpu = CpuCameraViews.Start();
		// Snapshot - a modifier could add or remove cameras while we iterate.
		_cameraViewScratch.Clear();
		_cameraViewScratch.AddRange( Cameras );

		// One sorted modifier set serves every camera this tick.
		var modifiers = IsEditor ? null : CameraComponent.GatherModifiers( this, _cameraModifierScratch );

		foreach ( var camera in _cameraViewScratch )
		{
			if ( !camera.IsValid() || !camera.Active )
				continue;

			camera.ComposeView( modifiers );
		}

		_cameraModifierScratch.Clear();
	}

	List<IRenderThread> renderThreadEventTargets = new();

	/// <summary>
	/// Screen panels in draw order, captured when rendering is prepared. Sorted here so the render
	/// thread neither walks the object index nor sorts every frame.
	/// </summary>
	internal List<ScreenPanel> renderScreenPanels = new();

	internal void PreRender()
	{
		if ( Profiler.ScopesActive ) TickComponentsProfiled( preRenderComponents, TickPhase.PreRender );
		else foreach ( var c in preRenderComponents.EnumerateLocked() ) c.OnPreRenderInternal();
	}

	/// <summary>
	/// Snapshot the <see cref="IRenderThread"/> components and screen panels the frame's drawing reads, so the render
	/// thread never walks the object index. Only called on the main thread after the render thread has finished.
	/// </summary>
	void CaptureRenderSnapshots()
	{
		renderThreadEventTargets.Clear();
		GetAll( renderThreadEventTargets );

		renderScreenPanels.Clear();
		GetAll( renderScreenPanels );
		SortScreenPanels( renderScreenPanels );
	}

	/// <summary>
	/// Sort by ZIndex, keeping scene order for equal ZIndex so overlapping panels draw
	/// in a predictable order. List.Sort isn't stable; a stable insertion sort is fine
	/// for the handful of panels a scene has and doesn't allocate.
	/// </summary>
	static void SortScreenPanels( List<ScreenPanel> panels )
	{
		for ( int i = 1; i < panels.Count; i++ )
		{
			var panel = panels[i];
			int j = i - 1;

			while ( j >= 0 && panels[j].ZIndex > panel.ZIndex )
			{
				panels[j + 1] = panels[j];
				j--;
			}

			panels[j + 1] = panel;
		}
	}

	static readonly ProfileScope CpuEditorTick = new( "Scene.EditorTick" );
	static readonly ProfileScope CpuGameTick = new( "Scene.GameTick" );
	static readonly ProfileScope CpuFixedUpdate = new( "Scene.FixedUpdate" );
	static readonly ProfileScope CpuProcessDeletes = new( "Scene.ProcessDeletes" );
	static readonly ProfileScope CpuPendingStarts = new( "Scene.PendingStarts" );
	static readonly ProfileScope CpuCameraViews = new( "Scene.CameraViews" );
	static readonly ProfileScope CpuStageStart = new( "Scene.StageStart" );
	static readonly ProfileScope CpuStageEnd = new( "Scene.StageEnd" );
	static readonly ProfileScope CpuSignalInterpolation = new( "Scene.Signal.Interpolation" );
	static readonly ProfileScope CpuSignalStartUpdate = new( "Scene.Signal.StartUpdate" );
	static readonly ProfileScope CpuSignalUpdateBones = new( "Scene.Signal.UpdateBones" );
	static readonly ProfileScope CpuSignalFinishUpdate = new( "Scene.Signal.FinishUpdate" );
	static readonly ProfileScope CpuSignalStartFixedUpdate = new( "Scene.Signal.StartFixedUpdate" );
	static readonly ProfileScope CpuSignalPhysicsStep = new( "Scene.Signal.PhysicsStep" );
	static readonly ProfileScope CpuSignalFinishFixedUpdate = new( "Scene.Signal.FinishFixedUpdate" );

	Action _internalFixedUpdate;

	private void FixedUpdate()
	{
		if ( !ProjectSettings.Physics.UseFixedUpdate )
		{
			InternalFixedUpdate();
		}
		else
		{
			fixedUpdate.Frequency = ProjectSettings.Physics.FixedUpdateFrequency;

			IsFixedUpdate = true;
			fixedUpdate.Run( _internalFixedUpdate ??= InternalFixedUpdate, Time.NowDouble, ProjectSettings.Physics.MaxFixedUpdates );
			IsFixedUpdate = false;
		}
	}

	/// <summary>
	/// This is called in EditorTick and GameTick. It's only called in EditorTick if we're actually
	/// an editor scene.
	/// </summary>
	void SharedTick()
	{
		DispatchLogEvents();
		using ( CpuStageStart.Start() ) Scene.RunEvent<ISceneStage>( x => x.Start() );

		SceneNetworkSystem networkUpdate = null;

		// Gameplay or PreRender can close the scene or replace the session between sends.
		bool CanSend() => networkUpdate is not null && networkUpdate == SceneNetworkSystem.Instance && IsValid;

		if ( !IsEditor )
		{
			using ( PerformanceStats.Timings.Network.Scope() )
			{
				networkUpdate = SceneNetworkUpdate();
			}
		}

		// no profile scope, profile inside instead
		{
			FixedUpdate();
		}

		if ( !IsValid )
			return;

		{
			ProcessDeletes();

			using ( CpuSignalStartUpdate.Start() )
			{
				Signal( GameObjectSystem.Stage.StartUpdate );
			}

			using ( PerformanceStats.Timings.Update.Scope() )
			{
				PreTickReset();
				InternalUpdate();
			}

			using ( CpuSignalUpdateBones.Start() )
			{
				Signal( GameObjectSystem.Stage.UpdateBones );
			}

			// The cameras' views become final here - PreRender and rendering read a settled camera.
			UpdateCameraViews();

			// Sample input and aim together while the camera reflects this frame's look input.
			if ( CanSend() )
			{
				using ( PerformanceStats.Timings.Network.Scope() )
				{
					SendClientTick( networkUpdate );
				}
			}

			if ( !Application.IsHeadless )
			{
				using ( PerformanceStats.Timings.Render.Scope() )
				{
					PreRender();
				}
			}

			ProcessDeletes();

			using ( CpuSignalFinishUpdate.Start() )
			{
				Signal( GameObjectSystem.Stage.FinishUpdate );
			}
		}

		if ( CanSend() )
		{
			using ( PerformanceStats.Timings.Network.Scope() )
			{
				SceneNetworkSnapshots( networkUpdate );
			}
		}

		using ( CpuStageEnd.Start() ) Scene.RunEvent<ISceneStage>( x => x.End() );

		using ( PerformanceStats.Timings.Async.Scope() )
		{
			SyncContext.FrameStage.PreRender.Trigger( this, ownOnly: IsEditor );
		}
	}

	internal void SyncServerTime()
	{
		if ( Networking.IsHost ) return;

		// Estimate what the server time is now
		estimatedServerTime += TimeDelta;

		// How far off are we?
		var timeDifference = Math.Abs( TimeNow - estimatedServerTime );

		// If the time difference is large, snap to it
		if ( timeDifference > 0.25f )
		{
			var previousFrame = TimeNow - TimeDelta;
			TimeNow = estimatedServerTime;

			// Buffers reject out-of-order samples. After a rewind even fresh snapshots
			// would be ignored until the clock caught up to the old timeline.
			if ( TimeNow < previousFrame )
				GetSystem<InterpolationSystem>()?.OnClockRewind();

			return;
		}

		// Smoothly lerp to the correct time
		// The larger the difference, the faster we lerp
		TimeNow = MathX.Lerp( TimeNow, estimatedServerTime, RealTime.Delta + timeDifference );
	}

	internal void UpdateTime( double delta )
	{
		if ( delta <= 0.0 ) return;

		TimeDelta = delta * TimeScale;
		TimeNow += TimeDelta;
	}

	bool _hasTicked;

	/// <summary>
	/// Scenes nobody ticks never trigger the frame stages: their waits resume with another scene's.
	/// </summary>
	bool IFrameStageSource.TriggersFrameStages => _hasTicked && IsValid && !IsSuspended;

	bool _isNestedTick;

	/// <summary>
	/// Tick a scene that's shown inside the game's frame, such as a 3D skybox or a scene panel. The player and the network
	/// session belong to the game's scene, so this sends no client tick or snapshots and leaves players' input for the game.
	/// </summary>
	internal void NestedTick( double timeDelta )
	{
		using var scope = PushScope();
		var wasNested = _isNestedTick;
		_isNestedTick = true;

		// GameTick takes 0 as time that's already advanced and keeps the last delta, here it's a parent that stands still
		if ( timeDelta <= 0.0 ) TimeDelta = 0;

		try
		{
			GameTick( timeDelta );
		}
		finally
		{
			_isNestedTick = wasNested;
		}
	}

	public void GameTick( double timeDelta = 0.1 )
	{
		using var cpu = CpuGameTick.Start();
		if ( !IsValid || IsSuspended ) return;

		_hasTicked = true;

		UpdateTime( timeDelta );

		if ( Camera is not null )
		{
			gizmoInstance.Input.Camera = Camera.SceneCamera;

			UpdateDefaultListener();
		}

		using var timeScope = Time.PushScope( TimeNow, TimeDelta );
		using var gizmoScope = gizmoInstance?.PushScope();

		using ( PerformanceStats.Timings.Async.Scope() )
		{
			SyncContext.FrameStage.Update.Trigger( this );
		}

		// A frame continuation can close a ScenePanel and destroy the scene we're ticking.
		if ( !IsValid || IsLoading )
			return;

		if ( Game.IsPaused )
		{
			PausedNetworkTick();
			return;
		}

		SharedTick();

		// If we started loading, then try to run a full tick again - because we might
		// be able to immediately finish the load and be ready to render propertly on
		// the next render! This frame's time has already been advanced, so don't advance it again.
		if ( IsLoading )
		{
			GameTick( 0 );
		}

	}

	/// <summary>
	/// Simulation is paused, but changes made from RPCs, UI or console still need to replicate.
	/// </summary>
	void PausedNetworkTick()
	{
		if ( IsEditor )
			return;

		using ( PerformanceStats.Timings.Network.Scope() )
		{
			if ( SceneNetworkUpdate() is not { } system )
				return;

			if ( system == SceneNetworkSystem.Instance && IsValid )
				SceneNetworkSnapshots( system );
		}
	}

	Input.Context FixedUpdateInputContext { get; set; } = Input.Context.Create( "Scene.FixedUpdate" );

	internal void InternalFixedUpdate()
	{
		if ( !IsValid )
			return;

		using var cpu = CpuFixedUpdate.Start();
		FixedUpdateInputContext.Flip();
		using var _ = FixedUpdateInputContext.Push();

		try
		{
			using ( CpuSignalStartFixedUpdate.Start() ) Signal( GameObjectSystem.Stage.StartFixedUpdate );

			// All components that have not had OnStart() called yet
			// ?: Is there a chance this gets called before Update()? Should this even be here

			RunPendingStarts();

			using ( PerformanceStats.Timings.Update.Scope() )
			{
				if ( Profiler.ScopesActive )
					TickComponentsProfiled( fixedUpdateComponents, TickPhase.FixedUpdate );
				else
				{
					foreach ( var c in fixedUpdateComponents.EnumerateLocked() )
					{
						if ( !c.IsValid() )
							continue;

						c.InternalFixedUpdate();
					}
				}
			}

			using ( CpuSignalPhysicsStep.Start() ) Signal( GameObjectSystem.Stage.PhysicsStep );

			if ( !IsValid )
				return;

			if ( !IsEditor )
			{
				using ( PerformanceStats.Timings.NavMesh.Scope() )
				{
					Nav_Update();
				}
			}

			using ( CpuProcessDeletes.Start() )
			{
				ProcessDeletes();
			}

			using ( PerformanceStats.Timings.Async.Scope() )
			{
				SyncContext.FrameStage.FixedUpdate.Trigger( this );
			}

			using ( CpuSignalFinishFixedUpdate.Start() ) Signal( GameObjectSystem.Stage.FinishFixedUpdate );
		}
		finally
		{
			// Players' input is for the game's fixed update, it's still waiting if another scene's comes first
			if ( !IsEditor && !_isNestedTick )
				Connection.ClearFixedUpdateContextInput();
		}
	}
}
