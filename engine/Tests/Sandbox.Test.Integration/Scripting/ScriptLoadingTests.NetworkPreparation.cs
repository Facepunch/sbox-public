using Sandbox.Network;
using System.Linq;

namespace ScriptingTests;

public partial class ScriptLoadingTests
{
	[TestMethod]
	public void PreparedNetworkScriptsUseLatestSourcesAndKeepStartupOrder()
	{
		var host = new StringTable( "Scripts", true );
		host.SetString( "a-first.csx", "class StalePreparedScript {}" );
		host.SetString( "z-old.csx", "class RemovedPreparedScript : Component { [Sync] public int Value { get; set; } }" );
		var client = new StringTable( "Scripts", true );
		var scripting = Game.Scripting;
		scripting.InitializeNetworking( client, isClient: true );
		ExchangeScripts( host, client, snapshot: true );

		var preparing = scripting.PrepareNetworkFilesAsync( default );
		host.SetString( "a-first.csx", "[Global] int PreparedJoinOrder = 0; void AppendPreparedJoinOrder( int digit ) { PreparedJoinOrder = PreparedJoinOrder * 10 + digit; } AppendPreparedJoinOrder( PreparedJoinHelper.Digit() ); class LatestPreparedScript {}" );
		host.Remove( "z-old.csx" );
		host.SetString( "z-helper.csx", "AppendPreparedJoinOrder( 7 ); class PreparedJoinHelper { public static int Digit() { return 4; } }" );
		ExchangeScripts( host, client );

		var prepared = preparing.GetAwaiter().GetResult();
		Assert.IsNotNull( prepared );
		Assert.IsNull( Game.TypeLibrary.GetType( "StalePreparedScript" ) );
		Assert.IsNull( Game.TypeLibrary.GetType( "LatestPreparedScript" ) );

		var loaded = scripting.LoadNetworkFiles( prepared );
		Assert.IsTrue( loaded.Success, string.Join( "\n", loaded.Diagnostics ) );
		Assert.IsTrue( loaded.Published );
		Assert.IsNull( Game.TypeLibrary.GetType( "StalePreparedScript" ) );
		Assert.IsNull( Game.TypeLibrary.GetType( "RemovedPreparedScript" ) );
		Assert.IsNotNull( Game.TypeLibrary.GetType( "LatestPreparedScript" ) );
		Assert.AreEqual( 47, scripting.Globals.Get<int>( "PreparedJoinOrder" ) );
	}

	[TestMethod]
	public void PreparedNetworkScriptsReportMappedDiagnosticsFromLatestSources()
	{
		const string path = "join-script.csx";
		var host = new StringTable( "Scripts", true );
		host.SetString( path, "[Global] int StalePreparedStarts = 0; StalePreparedStarts++; class StalePreparedStartup {}" );
		var client = new StringTable( "Scripts", true );
		var scripting = Game.Scripting;
		scripting.InitializeNetworking( client, isClient: true );
		ExchangeScripts( host, client, snapshot: true );

		var preparing = scripting.PrepareNetworkFilesAsync( default );
		host.SetString( path, "#line 31 \"authored-join-script.csx\"\nclass BrokenPreparedScript : Component { [Sync] public int = ; }" );
		ExchangeScripts( host, client );

		var prepared = preparing.GetAwaiter().GetResult();
		Assert.IsNotNull( prepared );
		var actual = scripting.LoadNetworkFiles( prepared );
		Assert.IsFalse( actual.Success );
		Assert.IsFalse( actual.Published );
		var error = actual.Diagnostics.First( diagnostic => diagnostic.Code == "SCR_CODEGEN" );
		Assert.AreEqual( "authored-join-script.csx", error.FilePath );
		Assert.AreEqual( 31, error.Line );
		Assert.IsNull( Game.TypeLibrary.GetType( "StalePreparedStartup" ) );
		Assert.AreEqual( 0, scripting.Globals.Get( "StalePreparedStarts", 0 ) );

		var synchronous = scripting.LoadNetworkFiles();
		Assert.AreEqual( synchronous.Success, actual.Success );
		Assert.AreEqual( synchronous.Published, actual.Published );
		Assert.AreEqual( synchronous.RequiresReload, actual.RequiresReload );
		CollectionAssert.AreEqual(
			synchronous.Diagnostics.Select( diagnostic => (diagnostic.Code, diagnostic.Message, diagnostic.FilePath, diagnostic.Line, diagnostic.Column, diagnostic.Start, diagnostic.Length) ).ToArray(),
			actual.Diagnostics.Select( diagnostic => (diagnostic.Code, diagnostic.Message, diagnostic.FilePath, diagnostic.Line, diagnostic.Column, diagnostic.Start, diagnostic.Length) ).ToArray() );
	}
}
