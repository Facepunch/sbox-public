using NativeEngine;
using System.Threading;

namespace Sandbox;

public partial class Scene : GameObject
{
	readonly List<LoadingContext> _loadingTasks = [];
	Task _loadingMainTask;
	string _loadingFailure;

	/// <summary>
	/// Why the last load failed, if a loading task threw a <see cref="Component.SceneLoadException"/>.
	/// </summary>
	internal string LoadingFailure => _loadingFailure;

	void RemoveCompletedLoadingTasks()
	{
		_loadingFailure ??= _loadingTasks.FirstOrDefault( x => x.IsCompleted && x.FailReason is not null )?.FailReason;
		_loadingTasks.RemoveAll( x => x.IsCompleted );
	}

	internal void AddLoadingTask( LoadingContext loadingTask )
	{
		_loadingTasks.Add( loadingTask );
		LoadingScreen.UpdateLoadingTasks( _loadingTasks );
	}

	/// <summary>
	/// Start loading what's in the scene, unless we already are: wait for the loading tasks, then generate the navmesh,
	/// fire <see cref="ISceneLoadingEvents.AfterLoad"/>, start components and let networking know.
	/// Useful if you build the scene yourself.
	/// </summary>
	public bool StartLoading() => StartLoadingCore( null );

	/// <summary>
	/// Start loading, unless we already are, and get the loading to wait for. It stops early once
	/// <paramref name="isCurrent"/> says it's out of date.
	/// </summary>
	internal Task StartLoading( Func<bool> isCurrent )
	{
		StartLoadingCore( isCurrent );
		return _loadingMainTask ?? Task.CompletedTask;
	}

	bool StartLoadingCore( Func<bool> isCurrent )
	{
		if ( _resolving || _loadingMainTask is { IsCompleted: false } ) return false;

		_loadingFailure = null;

		// a load its caller cancelled leaves its source cancelled
		if ( _load is not { IsCancellationRequested: false } )
			_load = new CancellationTokenSource();

		_loadingMainTask = FinishLoading( _load.Token, isCurrent );
		return true;
	}

	/// <summary>
	/// Cancel loading. It still waits for its tasks, but never says it finished.
	/// </summary>
	internal void CancelLoading()
	{
		_load?.Cancel();
		_load = null;
		LoadingScreen.IsVisible = false;
	}

	/// <summary>
	/// Whether any of the loading tasks its load waits for (components' <c>OnLoad</c>) is still running.
	/// </summary>
	internal bool HasLoadingTasks
	{
		get
		{
			RemoveCompletedLoadingTasks();
			return _loadingTasks.Count > 0;
		}
	}

	/// <summary>
	/// Return true if we're in an initial loading phase
	/// </summary>
	public bool IsLoading
	{
		get
		{
			RemoveCompletedLoadingTasks();

			if ( _resolving ) return true;
			if ( _loadingMainTask is null ) return false;
			if ( _loadingMainTask.IsCompleted ) return false;

			return true;
		}
	}

	/// <summary>
	/// Wait for scene loading to finish - starting it, if it hasn't.
	/// </summary>
	internal Task WaitForLoading()
	{
		StartLoadingCore( null );
		return _loadingMainTask ?? Task.CompletedTask;
	}

	/// <param name="cts">Cancelled when a newer load takes over.</param>
	/// <param name="isCurrent">Says whether what this loading is for is still wanted - a snapshot from a handshake that's been replaced isn't.</param>
	async Task FinishLoading( CancellationToken cts = default, Func<bool> isCurrent = null )
	{
		bool IsStale() => isCurrent?.Invoke() == false;
		bool ShouldStop() => !IsValid || cts.IsCancellationRequested || IsStale();

		var reveal = false;
		try
		{
			var instance = IGameInstance.Current;

			// wait one frame for all the tasks to build up
			await Task.Yield();

			if ( IsStale() )
				return;

			// wait for all the loading tasks to finish
			while ( _loadingTasks.Count > 0 )
			{
				LoadingScreen.UpdateLoadingTasks( _loadingTasks );
				await Task.WhenAny( _loadingTasks.Select( x => x.Task ) );

				if ( IsStale() )
					return;

				RemoveCompletedLoadingTasks();
			}

			// Remove all the tasks
			LoadingScreen.UpdateLoadingTasks( [] );

			if ( ShouldStop() ) return;

			// Whoever's loading decides what a failure means - see LoadingFailure
			if ( _loadingFailure is { } failure )
			{
				Log.Warning( failure );
				return;
			}

			// generated after everything is loaded; it reads the physics world alone, so it's generated while the renderer
			// finishes what it makes below rather than after it (a cold Construct load on an RX 5700 XT: 6 s of navmesh
			// after 19 s of pipelines, the builders' last seconds leaving most processors idle)
			Task navMesh = null;
			if ( NavMesh.IsEnabled && this is not PrefabScene )
			{
				LoadingScreen.Subtitle = "Generating NavMesh..";
				navMesh = NavMesh.Load( PhysicsWorld );
			}

			// The models and textures the renderer still loads in the background for what's loaded
			if ( this is not PrefabScene ) await BorealisVulkanRenderBackend.WaitForContent( this );

			if ( navMesh is not null )
			{
				await navMesh;

				if ( ShouldStop() )
					return;

				LoadingScreen.Subtitle = "Loading Finished..";
			}

			if ( ShouldStop() ) return;

			//
			// Some people are locking up forever. Need more info.
			//

			//while ( NativeEngine.ResourceSystem.HasPendingWork() )
			//{
			//	LoadingScreen.Subtitle = "Loading Resources..";
			//	await Task.DelayRealtime( 100 );
			//}

			// While the loading screen is still up, give back the free space the load left in the managed heap
			if ( this is not PrefabScene ) await ClosedGameMemory.CompactAfterLoad( this, contentLoaded: true );

			if ( ShouldStop() ) return;

			// Finish where the game ticks next, so its first tick and render are in the frame the loading screen goes in
			if ( this is not PrefabScene ) await BorealisVulkanRenderBackend.BeforeLoadFinishes();

			if ( ShouldStop() ) return;

			using ( Push() )
			{
				// tell the game instance we finished loading
				instance?.OnLoadingFinished();

				if ( IsStale() )
					return;

				// shoot events
				RunEvent<ISceneLoadingEvents>( x => x.AfterLoad( this ) );

				if ( IsStale() )
					return;

				// Run pending startups
				RunPendingStarts();

				if ( IsStale() )
					return;

				// Pipelines the load made go to disk: the drawing device's
				if ( WantsSystemScene && this is not PrefabScene && !Application.IsUnitTest && RenderBackend.Default is BorealisVulkanRenderBackend borealis )
					borealis.FlushPipelineCache();

				// Tell networking we've finished loading, lets players join
				var sceneInformation = Components.Get<SceneInformation>();
				SceneNetworkSystem.OnLoadedScene( sceneInformation?.Title );
			}

			// The bar fills on the way out
			if ( this == Game.ActiveScene && LoadingScreen.IsVisible ) LoadProgress.Complete();

			// On Borealis.Vulkan the screen stays up while the game's first frames draw behind it, the spawned player's view among them
			reveal = this is not PrefabScene && WantsSystemScene && BorealisVulkanRenderBackend.HoldsReveal;
		}
		finally
		{
			// A newer load that took over owns the screen and the main task now - and one that's out of date, or a load
			// still resolving, leaves the screen to whatever's replacing it
			if ( !cts.IsCancellationRequested )
			{
				_loadingMainTask = default;

				if ( !IsStale() && !_resolving )
				{
					if ( reveal ) _ = BorealisVulkanRenderBackend.RevealWhenDrawn( this );
					else LoadingScreen.IsVisible = false;
				}
			}
		}
	}
}

public class LoadingContext
{
	/// <summary>
	/// The title of this loading task
	/// </summary>
	public string Title { get; set; }

	/// <summary>
	/// True if the task has completed
	/// </summary>
	public bool IsCompleted => Task?.IsCompleted ?? true;

	/// <summary>
	/// The task itself
	/// </summary>
	internal Task Task { get; set; }

	/// <summary>
	/// Why this task failed, if it threw a <see cref="Component.SceneLoadException"/>.
	/// </summary>
	internal string FailReason { get; set; }
}
