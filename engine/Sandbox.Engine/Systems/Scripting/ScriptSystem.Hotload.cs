using System.Reflection;

namespace Sandbox;

public sealed partial class ScriptSystem
{
	/// <summary>
	/// Rebuilds declarations against incoming C# dependencies and queues both assemblies for the same migration.
	/// Existing startup statements are not executed again.
	/// </summary>
	internal IDisposable PrepareHotload( IReadOnlyList<Assembly> incoming, HotloadManager manager )
	{
		var upgrader = manager.Hotload.GetUpgrader<ScriptRuntimeUpgrader>();
		var bindings = new Sandbox.Utility.DisposeAction( () =>
		{
			upgrader.Reset();
			manager.Hotload.RetainedAssemblies = null;
			_resolver.IncomingAssemblies = [];
			_runtime.InvalidateBindings();
		} );

		Assembly rebuilt;
		try
		{
			CheckContextAccess();
			// Finish background compilation before migration walks its closures and CLR metadata.
			Module.StopWarmup();
			if ( !incoming.Any( assembly => _registeredAssemblies.Any( image => image.GetReferencedAssemblies()
				.Any( reference => reference.Name == assembly.GetName().Name ) ) ) )
			{
				// Even unrelated packages invalidate binding versions. Keep live captures without
				// publishing new CLR types or replaying startup.
				if ( incoming.Count == 0 ) return null;

				upgrader.Prepare( Module );
				return new Sandbox.Utility.DisposeAction( upgrader.Reset );
			}

			upgrader.Prepare( Module );
			_resolver.IncomingAssemblies = incoming;
			_runtime.InvalidateBindings();
			// Retain file ownership and captured state while rebuilding against incoming C# types.
			using var update = Module.PrepareRebind();
			ValidateUpdate( update );

			// Staged publication does not invoke the convenience API's attribute validation.
			foreach ( var type in update.Types )
			{
				_ = type.GetCustomAttributes( false );
				foreach ( var member in type.GetMembers( BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly ) )
				{
					_ = member.GetCustomAttributes( false );
				}
			}

			Module.Publish( update );
			rebuilt = update.Assembly;
		}
		catch ( Exception e ) when ( e is not OutOfMemoryException )
		{
			// A live script can still use its old C# base until a compatible edit lets us rebuild it.
			upgrader.Reset();
			manager.Hotload.RetainedAssemblies = _registeredAssemblies;
			Log.Warning( e, "Couldn't rebuild scripts against the incoming package. Keeping the previous script types." );
			return bindings;
		}

		var previous = _registeredAssemblies;
		_registeredAssemblies = [rebuilt];
		manager.ReplaceScriptAssemblies( _watchedAssemblies, rebuilt );
		_watchedAssemblies = _registeredAssemblies;

		// Publish to each catalog before migration runs script static initializers.
		foreach ( var library in _libraries )
		{
			try
			{
				foreach ( var assembly in previous )
				{
					library.RemoveAssembly( assembly );
				}
				library.AddAssembly( rebuilt, true );
			}
			catch ( Exception e ) when ( e is not OutOfMemoryException )
			{
				Log.Warning( e, "Some rebuilt script types could not be registered." );
			}
		}

		return bindings;
	}
}
