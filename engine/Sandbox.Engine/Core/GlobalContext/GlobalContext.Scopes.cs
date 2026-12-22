using System.Threading;

namespace Sandbox.Engine;

internal partial class GlobalContext
{
	/// <summary>
	/// Should rarely have to get called, game scope is implicit. Will need to be called if we're
	/// in the menu scope, and have to call something in the game scope.
	/// </summary>
	public static GlobalContextScope GameScope() => new( Game, clearAsyncContext: true );

	/// <summary>
	/// Should only be called at a really high level, when doing menu stuff
	/// </summary>
	public static GlobalContextScope MenuScope() => new( Menu );

	public struct GlobalContextScope : IDisposable
	{
		TaskContextScope _scope;
		public GlobalContextScope( GlobalContext context, bool clearAsyncContext = false ) => _scope = new( context, clearAsyncContext );
		public void Dispose() => _scope.Dispose();
	}
}
