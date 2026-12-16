namespace Sandbox;

public partial class Scene : GameObject
{
	/// <summary>
	/// Run an event on all components. The find argument is unused when calling this on a scene.
	/// </summary>
	public override void RunEvent<T>( Action<T> action, FindMode find = FindMode.EnabledInSelfAndDescendants )
	{
		var profiling = Profiler.ScopesActive;
		foreach ( var c in Query<T>() )
		{
			try
			{
				using var cpu = profiling && c is not null ? ProfileCallbackScopes.ForType( c.GetType(), EventScopeName<T>.Value ).Start() : default;
				action( c );
			}
			catch ( System.Exception e )
			{
				Log.Warning( e, e.Message );
			}
		}

	}

	internal static class EventScopeName<T>
	{
		internal static readonly string Value = $"Event<{typeof( T ).FullName ?? typeof( T ).Name}>";
	}

	internal void RunBodyEvent( Rigidbody body, Action<IScenePhysicsEvents, Rigidbody> action )
	{
		var profiling = Profiler.ScopesActive;
		foreach ( var listener in bodyEventListeners.EnumerateLocked() )
		{
			if ( listener is IValid { IsValid: false } ) continue;

			try
			{
				using var cpu = profiling ? ProfileCallbackScopes.ForType( listener.GetType(), EventScopeName<IScenePhysicsEvents>.Value ).Start() : default;
				action( listener, body );
			}
			catch ( Exception e )
			{
				Log.Warning( e, e.Message );
			}
		}
	}

	/// <summary>
	/// Run an IRenderThread event using the snapshot published during render preparation.
	/// Safe to call from the render thread: the main thread only refills the list after joining rendering.
	/// </summary>
	internal void RunRenderThreadEvent( CameraComponent camera, Sandbox.Rendering.Stage stage, Sandbox.Rendering.StagePlan plan = null )
	{
		var profiling = Profiler.ScopesActive;
		foreach ( var c in renderThreadEventTargets )
		{
			try
			{
				using var cpu = profiling ? ProfileCallbackScopes.ForType( c.GetType(), "OnRenderStage" ).Start() : default;
				c.OnRenderStage( camera, stage, plan );
			}
			catch ( System.Exception e )
			{
				Log.Warning( e, e.Message );
			}
		}
	}

	/// <summary>
	/// Whether anything that reacts to render stages (<see cref="RunRenderThreadEvent"/>) may draw at <paramref name="stage"/>
	/// for <paramref name="camera"/>.
	/// </summary>
	internal bool RenderThreadEventDrawsAt( CameraComponent camera, Sandbox.Rendering.Stage stage, Sandbox.Rendering.StagePlan plan = null )
	{
		foreach ( var c in renderThreadEventTargets )
		{
			if ( c.DrawsAt( camera, stage, plan ) ) return true;
		}

		return false;
	}

	/// <summary>
	/// What the things that react to render stages and may draw at <paramref name="stage"/> for <paramref name="camera"/> read,
	/// for the view's plan (<paramref name="plan"/>).
	/// </summary>
	internal Sandbox.Rendering.StageInputs RenderThreadEventInputsAt( CameraComponent camera, Sandbox.Rendering.Stage stage, Sandbox.Rendering.StagePlan plan )
	{
		var inputs = Sandbox.Rendering.StageInputs.None;
		foreach ( var c in renderThreadEventTargets )
		{
			if ( c.DrawsAt( camera, stage, plan ) ) inputs |= c.InputsAt( camera, stage, plan );
		}

		return inputs;
	}

	/// <summary>Tell what reacts to render stages that <paramref name="stage"/> wasn't run for <paramref name="camera"/>.</summary>
	internal void RenderThreadEventSkipped( CameraComponent camera, Sandbox.Rendering.Stage stage )
	{
		foreach ( var c in renderThreadEventTargets ) c.SkippedStage( camera, stage );
	}
}

/// <summary>
/// A wrapper for scene event interfaces. Allows syntax sugar of something like
/// `IPlayerEvents.Post( x => x.OnPlayerHurt( this, amount ) )` instead of using
/// Scene.Run to call them manually.
/// </summary>
public interface ISceneEvent<T>
{
	/// <summary>
	/// Post an event to the entire scene, including GameObjectSystem's
	/// </summary>
	public static void Post( Action<T> action )
	{
		if ( !Game.ActiveScene.IsValid() ) return;

		Game.ActiveScene.RunEvent( action );
	}

	/// <summary>
	/// Post event to a specific GameObject (and its descendants by default - you can specify a <see cref="FindMode"/> to control this)
	/// </summary>
	public static void PostToGameObject( GameObject go, Action<T> action, FindMode find = FindMode.EnabledInSelfAndDescendants )
	{
		if ( !go.IsValid() ) return;

		go.RunEvent<T>( action, find );
	}
}
