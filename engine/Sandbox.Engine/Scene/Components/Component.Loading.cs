namespace Sandbox;

public partial class Component
{
	/// <summary>
	/// Thrown from <see cref="OnLoad(LoadingContext)"/> when we can't play without what it was loading.
	/// </summary>
	public class SceneLoadException( string message ) : Exception( message );

	protected virtual Task OnLoad()
	{
		return Task.CompletedTask;
	}

	protected virtual Task OnLoad( LoadingContext context )
	{
		return OnLoad();
	}

	private void LaunchLoader()
	{
		// A previous callback in this batch may have destroyed the component.
		var owner = GameObject;
		if ( owner is null )
			return;

		var scene = owner.Scene;

		// A prefab's cached template never awakes or runs, only its instances load.
		if ( scene is PrefabCacheScene )
			return;

		// Editor scenes only run callbacks for components that opt in with ExecuteInEditor - loading included.
		if ( scene is { IsEditor: true } && this is not ExecuteInEditor )
			return;

		var loadContext = new LoadingContext();

		Task task;
		try
		{
			task = OnLoad( loadContext );
		}
		catch ( SceneLoadException e )
		{
			// thrown without awaiting
			task = Task.FromException( e );
		}

		if ( task is null || task.IsCompletedSuccessfully || task.IsCanceled )
			return;

		loadContext.Task = WaitForLoad( task, owner, loadContext );

		// loading needs to hear about a failure, even one that's over already
		if ( (!loadContext.IsCompleted || loadContext.FailReason is not null) && scene.IsValid() )
			scene.AddLoadingTask( loadContext );
	}

	private async Task WaitForLoad( Task task, GameObject owner, LoadingContext context )
	{
		owner.BeginLoading();
		try
		{
			await task;
		}
		catch ( OperationCanceledException ) when ( task.IsCanceled )
		{
			// Owner-bound tasks can be cancelled when the object is disabled or destroyed.
		}
		catch ( SceneLoadException e )
		{
			// we can't play without it - the scene's load fails
			context.FailReason = e.Message;
		}
		catch ( Exception e )
		{
			Log.Error( e, $"Exception when calling 'OnLoad' on {GetType().Name}: {e.Message}" );
		}
		finally
		{
			owner.EndLoading();
		}
	}

	internal void OnLoadInternal()
	{
		CallbackBatch.Add( CommonCallback.Loading, this, "LaunchLoader" );
	}
}
