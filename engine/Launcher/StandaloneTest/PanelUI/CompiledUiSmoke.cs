using Sandbox.UI;

namespace Sandbox;

/// <summary>Exercise attributed callbacks in the published executable, where trimming matters.</summary>
internal partial class CompiledUiSmoke : CompiledUiSmokeBase
{
	int calls;
	[PanelEvent( "compiled-value" )]
	bool OnValue( int value ) { calls += value; return false; }

	internal static void Check()
	{
		var panel = new CompiledUiSmoke();
		try
		{
			panel.InitializeEvents();
			var e = new PanelEvent( "compiled-value", panel ) { Value = "3" };
			panel.DispatchEventImmediate( e );
			if ( panel.calls != 3 || e.Propagate ) throw new System.Exception( "Compiled UI event registration failed." );
			panel.DispatchEventImmediate( new PanelEvent( "inherited-smoke", panel ) );
			if ( panel.InheritedCalls != 1 ) throw new System.Exception( "Inherited UI event registration failed." );
			panel.SetProperty( "id", "compiled-ui-smoke" );
			panel.SetProperty( "AcceptsFocus", "true" );
			if ( panel.Id != "compiled-ui-smoke" || !panel.AcceptsFocus ) throw new System.Exception( "Compiled UI property binding failed." );
		}
		finally { panel.Delete( true ); }
	}
}

internal partial class CompiledUiSmokeBase : Panel
{
	protected int InheritedCalls;
	[PanelEvent( "inherited-smoke" )]
	protected void OnInherited() => InheritedCalls++;
}
