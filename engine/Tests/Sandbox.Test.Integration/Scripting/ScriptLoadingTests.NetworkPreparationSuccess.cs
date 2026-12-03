using Sandbox.Diagnostics;
using Sandbox.Network;
using System.Linq;

namespace ScriptingTests;

public partial class ScriptLoadingTests
{
	[TestMethod]
	public void UnchangedPreparedNetworkScriptsPublishGeneratedTypesAndRunStartupOnce()
	{
		var host = new StringTable( "Scripts", true );
		host.SetString( "z-last.csx", "AppendPreparedDigit( 2 ); class PreparedNetworkComponent : Component { [Sync] public int Value { get; set; } }" );
		host.SetString( "a-first.csx", "[Global] int PreparedOrder = 0; void AppendPreparedDigit( int digit ) { PreparedOrder = PreparedOrder * 10 + digit; } AppendPreparedDigit( 1 );" );
		var client = new StringTable( "Scripts", true );
		var scripting = Game.Scripting;
		scripting.InitializeNetworking( client, isClient: true );
		ExchangeScripts( host, client, snapshot: true );

		var prepared = scripting.PrepareNetworkFilesAsync( default ).GetAwaiter().GetResult();
		Assert.IsNotNull( prepared );
		Assert.IsNull( Game.TypeLibrary.GetType( "PreparedNetworkComponent" ) );
		Assert.AreEqual( 0, scripting.Globals.Get( "PreparedOrder", 0 ) );

		ScriptSystem.FileLoadResult first;
		var recording = Profiler.StartCapture( float.PositiveInfinity, collector: false );
		try
		{
			first = scripting.LoadNetworkFiles( prepared );
		}
		finally
		{
			Profiler.StopCapture();
		}
		var capture = recording.GetAwaiter().GetResult();
		var preparedSite = capture.Sites.Single( site => site.Name == "ScriptLoad.PublishPreparedNetworkFiles" );
		Assert.AreEqual( 1, capture.Spans.Count( span => span.ScopeId == preparedSite.Id ) );
		Assert.IsTrue( first.Success, string.Join( "\n", first.Diagnostics ) );
		Assert.IsTrue( first.Published );
		var type = Game.TypeLibrary.GetType( "PreparedNetworkComponent" );
		Assert.IsNotNull( type );
		Assert.IsTrue( ReflectionQueryCache.SyncProperties( type.TargetType ).Any( property => property.Property.Name == "Value" ) );
		Assert.AreEqual( 12, scripting.Globals.Get<int>( "PreparedOrder" ) );

		var replay = scripting.LoadNetworkFiles( prepared );
		Assert.IsTrue( replay.Success, string.Join( "\n", replay.Diagnostics ) );
		Assert.IsFalse( replay.Published );
		Assert.AreSame( type.TargetType, Game.TypeLibrary.GetType( "PreparedNetworkComponent" ).TargetType );
		Assert.AreEqual( 12, scripting.Globals.Get<int>( "PreparedOrder" ) );
	}
}
