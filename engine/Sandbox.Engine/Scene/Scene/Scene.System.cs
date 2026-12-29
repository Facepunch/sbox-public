using Sandbox.Engine;
using System.Text.Json.Nodes;

namespace Sandbox;

[Expose]
public partial class Scene
{
	Dictionary<Type, GameObjectSystem> systems = new();
	// Rebuilt after reference migration: hotload can add or remove the provider interface.
	[SkipHotload]
	readonly List<GameObjectSystem.ITraceProvider> traceProviders = new();

	/// <summary>
	/// Call dispose on all installed hooks
	/// </summary>
	void ShutdownSystems()
	{
		foreach ( var sys in systems.Values )
		{
			// Can become null during hotload development
			if ( sys is null ) continue;

			try
			{
				Directory.Remove( sys );
				RemoveObjectFromDirectory( sys );
				sys.Dispose();
			}
			catch ( System.Exception e )
			{
				Log.Warning( e, $"Exception when disposing GameObjectSystem '{sys.GetType()}'" );
			}
		}

		systems.Clear();
		traceProviders.Clear();
	}

	/// <summary>
	/// Find all types of SceneHook, create an instance of each one and install it.
	/// </summary>
	void InitSystems( bool includeGameSystems )
	{
		using ( Push() )
		{
			ShutdownSystems();

			var found = GlobalContext.Current.TypeLibrary.GetTypes<GameObjectSystem>()
				.Where( x => !x.IsAbstract )
				.Where( x => includeGameSystems || x.TargetType.Assembly == typeof( Scene ).Assembly )
				.ToArray();

			foreach ( var f in found )
			{
				var e = f.Create<GameObjectSystem>( [this] );
				if ( e is null ) continue;

				ApplyGameObjectSystemConfig( e );

				systems[e.GetType()] = e;
				if ( e is GameObjectSystem.ITraceProvider traceProvider ) traceProviders.Add( traceProvider );
				AddObjectToDirectory( e );
			}
		}
	}

	/// <summary>
	/// Dispose and recreate all existing systems without rediscovering types.
	/// </summary>
	internal void ReloadSystems()
	{
		if ( systems.Count == 0 )
			return;

		using ( Push() )
		{
			var types = systems.Keys.ToArray();
			ShutdownSystems();

			foreach ( var type in types )
			{
				var e = GlobalContext.Current.TypeLibrary.GetType( type )?.Create<GameObjectSystem>( [this] );
				if ( e is null ) continue;

				ApplyGameObjectSystemConfig( e );

				systems[e.GetType()] = e;
				if ( e is GameObjectSystem.ITraceProvider traceProvider ) traceProviders.Add( traceProvider );
				AddObjectToDirectory( e );
			}
		}
	}

	internal void RebuildTraceProviders()
	{
		traceProviders.Clear();
		foreach ( var system in systems.Values )
			if ( system is GameObjectSystem.ITraceProvider provider ) traceProviders.Add( provider );
	}

	/// <summary>
	/// Apply configuration values to a GameObjectSystem with priority:
	/// 1. Project-wide value (from <see cref="ProjectSettings.Systems"/>)
	/// 2. Default value (already set by property initializer)
	/// Scene-specific overrides are applied during deserialization via <see cref="ApplyGameObjectSystemOverrides(JsonNode)"/>
	/// </summary>
	void ApplyGameObjectSystemConfig( GameObjectSystem system )
	{
		var systemType = GlobalContext.Current.TypeLibrary.GetType( system.GetType() );
		if ( systemType is null ) return;

		using ( Push() )
		{
			foreach ( var property in systemType.Properties.Where( x => x.HasAttribute<PropertyAttribute>() ) )
			{
				if ( !property.CanWrite ) continue;

				// Apply project-wide value if it exists
				if ( ProjectSettings.Systems.TryGetPropertyValue( systemType, property, out var value ) )
				{
					try
					{
						property.SetValue( system, value );
					}
					catch ( Exception ex )
					{
						Log.Warning( $"Failed to apply config value to {systemType.FullName}.{property.Name}: {ex.Message}" );
					}
				}
			}
		}
	}

	/// <summary>
	/// Signal a hook stage
	/// </summary>
	internal void Signal( in GameObjectSystem.Stage stage )
	{
		GetCallbacks( stage ).Run();
	}

	Dictionary<GameObjectSystem.Stage, TimedCallbackList> listeners = new Dictionary<GameObjectSystem.Stage, TimedCallbackList>();

	/// <summary>
	/// Get the hook container for this stage
	/// </summary>
	TimedCallbackList GetCallbacks( in GameObjectSystem.Stage stage )
	{
		if ( listeners.TryGetValue( stage, out var list ) )
			return list;

		list = new TimedCallbackList();
		listeners[stage] = list;
		return list;
	}

	/// <summary>
	/// Reset the listener metrics to 0, like before a benchmark or something
	/// </summary>
	internal void ResetListenerMetrics()
	{
		foreach ( var l in listeners.Values )
		{
			l.ClearMetrics();
		}
	}

	/// <summary>
	/// Get a JSON serializable list of metrics from the scene's listeners.
	/// (this is just internal object[] right now because I can't be fucked to exose it properly)
	/// </summary>
	internal object[] GetListenerMetrics()
	{
		return listeners.Values.SelectMany( x => x.GetMetrics() ).ToArray();
	}

	/// <summary>
	/// Call this method on this stage. This returns a disposable that will remove the hook when disposed.
	/// </summary>
	public IDisposable AddHook( GameObjectSystem.Stage stage, int order, Action action, string className, string description )
	{
		return GetCallbacks( stage ).Add( order, action, className, description );
	}

	/// <summary>
	/// Get a specific system by type.
	/// </summary>
	public T GetSystem<T>() where T : GameObjectSystem
	{
		return systems.TryGetValue( typeof( T ), out var sys ) ? sys as T : null;
	}

	/// <summary>
	/// Get a specific system by type.
	/// </summary>
	public void GetSystem<T>( out T val ) where T : GameObjectSystem
	{
		val = systems.TryGetValue( typeof( T ), out var sys ) ? sys as T : null;
	}

	/// <summary>
	/// Get a specific system by <see cref="TypeDescription"/>.
	/// </summary>
	internal GameObjectSystem GetSystemByType( TypeDescription type )
	{
		return systems.TryGetValue( type.TargetType, out var sys ) ? sys : null;
	}

	/// <summary>
	/// Get all systems belonging to this scene.
	/// </summary>
	internal Dictionary<Type, GameObjectSystem>.ValueCollection GetSystems()
	{
		return systems.Values;
	}
}
