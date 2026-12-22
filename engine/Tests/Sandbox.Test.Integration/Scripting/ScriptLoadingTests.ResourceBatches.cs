using Sandbox.Engine;
using System;

namespace ScriptingTests;

public partial class ScriptLoadingTests
{
	/// <summary>
	/// Resource startup binds forward references and publishes once; simultaneous caller/member edits migrate once.
	/// </summary>
	[TestMethod]
	public void ResourceScanAndWatcherPublishCoherentBatches()
	{
		files.WriteAllText( "a-caller.csx", "[Global] int Started = 0; Started = ResourceArt.Old(); class ResourceCaller { public int Read() { return ResourceArt.Old(); } }" );
		files.WriteAllText( "z-art.csx", "class ResourceArt { public static int Old() { return 17; } }" );
		var replace = context.ReplaceScriptAssembly;
		int publications = 0;
		context.ReplaceScriptAssembly = ( previous, incoming ) =>
		{
			publications++;
			return replace( previous, incoming );
		};
		try
		{
			ResourceLoader.LoadAllGameResource( files );
			Assert.IsNull( Game.Scripting.LastError, Game.Scripting.LastError?.ToString() );
			Assert.AreEqual( 1, publications );
			Assert.AreEqual( 17, Game.Scripting.Globals.Get<int>( "Started" ) );
			Assert.AreEqual( 17, Game.Scripting.Run<int>( "return new ResourceCaller().Read();" ) );

			files.WriteAllText( "a-caller.csx", "[Global] int Started = 0; Started = ResourceArt.New(); class ResourceCaller { public int Read() { return ResourceArt.New(); } }" );
			files.WriteAllText( "z-art.csx", "class ResourceArt { public static int New() { return 42; } }" );
			DispatchResourceChanges( "a-caller.csx", "z-art.csx" );

			Assert.IsNull( Game.Scripting.LastError, Game.Scripting.LastError?.ToString() );
			Assert.AreEqual( 2, publications );
			Assert.AreEqual( 42, Game.Scripting.Globals.Get<int>( "Started" ) );
			Assert.AreEqual( 42, Game.Scripting.Run<int>( "return new ResourceCaller().Read();" ) );
		}
		finally
		{
			context.ReplaceScriptAssembly = replace;
		}
	}

	/// <summary>
	/// Invalid source keeps its accepted definitions while unrelated valid edits publish and run.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void ResourceBatchIsolatesRejectedReplacement( bool networking )
	{
		if ( networking )
			files.WriteAllText( "net.csx", "class NetworkMarker : Component { [Sync] public int Value { get; set; } }" );

		files.WriteAllText( "a.csx", "class ResourceAccepted { public int Read() { return 3; } }" );
		files.WriteAllText( "b.csx", "[Global] int ResourceValue = 0; ResourceValue = 1;" );
		ResourceLoader.LoadAllGameResource( files );
		files.WriteAllText( "a.csx", "class Invalid { public int = ; }" );
		files.WriteAllText( "b.csx", "[Global] int ResourceValue = 0; ResourceValue = 9;" );
		DispatchResourceChanges( "a.csx", "b.csx" );
		Assert.IsFalse( Game.Scripting.RequiresReload );
		Assert.AreEqual( 3, Game.Scripting.Run<int>( "return new ResourceAccepted().Read();" ) );
		Assert.AreEqual( 9, Game.Scripting.Globals.Get<int>( "ResourceValue" ) );
		Assert.IsNull( Game.TypeLibrary.GetType( "Invalid" ) );
	}

	/// <summary>
	/// Two related files that are both rejected, then fixed one at a time, end up fully published.
	/// </summary>
	[TestMethod]
	public void ResourceWatcherPublishesFilesFixedOneAtATime()
	{
		const string brokenGate = "enum RepairOp { Add, Sub }\n[Title( Missing.Name )] class RepairGate : Component { [Sync] public RepairOp Op { get; set; } }";
		const string fixedGate = "enum RepairOp { Add, Sub }\nclass RepairGate : Component { [Sync] public RepairOp Op { get; set; } }";
		const string brokenTool = "class RepairTool : Component { [Rpc.Host( Missing.Flag )] public void Use() { } public int Read( RepairGate gate ) { return (int)gate.Op; } }";
		const string fixedTool = "class RepairTool : Component { [Rpc.Host] public void Use() { } public int Read( RepairGate gate ) { return (int)gate.Op; } }";

		ResourceLoader.LoadAllGameResource( files );
		files.WriteAllText( "repair-gate.csx", brokenGate );
		DispatchResourceChanges( "repair-gate.csx" );
		files.WriteAllText( "repair-tool.csx", brokenTool );
		DispatchResourceChanges( "repair-tool.csx" );
		Assert.IsNull( Game.TypeLibrary.GetType( "RepairGate" ) );
		Assert.IsNull( Game.TypeLibrary.GetType( "RepairTool" ) );

		files.WriteAllText( "repair-gate.csx", fixedGate );
		DispatchResourceChanges( "repair-gate.csx" );
		files.WriteAllText( "repair-tool.csx", fixedTool );
		DispatchResourceChanges( "repair-tool.csx" );

		Assert.IsFalse( Game.Scripting.RequiresReload );
		Assert.AreEqual( 0, Game.Scripting.Diagnostics.Count, string.Join( "\n", Game.Scripting.Diagnostics ) );
		Assert.IsNotNull( Game.TypeLibrary.GetType( "RepairTool" ), "The tool is missing." );
		Assert.IsNotNull( Game.TypeLibrary.GetType( "RepairGate" ), "The gate is missing." );
		Assert.IsNotNull( Game.TypeLibrary.GetType( "RepairOp" ), "The gate's enum is missing." );
	}

	/// <summary>
	/// Removing a parent and its dependent type in the same watcher notification retires both declarations.
	/// </summary>
	[TestMethod]
	public void ResourceWatcherRemovesRelatedFilesTogether()
	{
		files.WriteAllText( "parent.csx", "class ResourceParent {}" );
		files.WriteAllText( "child.csx", "class ResourceChild : ResourceParent {}" );
		ResourceLoader.LoadAllGameResource( files );
		Assert.IsNotNull( Game.TypeLibrary.GetType( "ResourceChild" ) );
		files.DeleteFile( "parent.csx" );
		files.DeleteFile( "child.csx" );
		DispatchResourceChanges( "parent.csx", "child.csx" );
		Assert.IsNull( Game.Scripting.LastError, Game.Scripting.LastError?.ToString() );
		Assert.IsNull( Game.TypeLibrary.GetType( "ResourceParent" ) );
		Assert.IsNull( Game.TypeLibrary.GetType( "ResourceChild" ) );
	}

	/// <summary>
	/// Scanning an additional package preserves previously loaded files and their captured state.
	/// </summary>
	[TestMethod]
	public void ResourceScanKeepsOtherPackageFiles()
	{
		files.WriteAllText( "first.csx", "int count = 0; int NextResourceCount() { return ++count; } class FirstResource {}" );
		ResourceLoader.LoadAllGameResource( files );
		Assert.AreEqual( 1, Game.Scripting.Run<int>( "return NextResourceCount();" ) );
		var package = new MemoryFileSystem();
		try
		{
			package.WriteAllText( "second.csx", "class SecondResource {}" );
			ResourceLoader.LoadAllGameResource( package );
			Assert.IsNotNull( Game.TypeLibrary.GetType( "FirstResource" ) );
			Assert.IsNotNull( Game.TypeLibrary.GetType( "SecondResource" ) );
			Assert.AreEqual( 2, Game.Scripting.Run<int>( "return NextResourceCount();" ) );
		}
		finally
		{
			package.Dispose();
		}
	}

	/// <summary>
	/// A bad indexer must not take an unrelated resource out of the batch, even if the
	/// declaration tries to supply the other file's source location.
	/// </summary>
	[TestMethod]
	[DataRow( "", "SCR_WRAP", "bad.csx", false )]
	[DataRow( "[Sandbox.Internal.SourceLocation( \"good.csx\", 1 )]", "SCR_TYPE", "bad.csx", false )]
	[DataRow( "#line 1 \"good.csx\"", "SCR_WRAP", "good.csx", false )]
	[DataRow( "#line 1 \"good.csx\"", "SCR_WRAP", "good.csx", true )]
	public void SyncIndexerOnlyRejectsItsOwnFile( string location, string expectedCode, string displayPath, bool portable )
	{
		var source = $$"""
			public class BadIndexer : Component
			{
				[Sync] public int Regular { get; set; }
				{{location}}
				[Sync] public int this[int i] { get => 0; set { } }
			}
			""";
		if ( portable )
		{
			// Exercise the metadata scan with two properties sharing the same Sync constructor.
			source = PortableScriptBatch( source );
		}

		var result = Game.Scripting.LoadFile( "bad.csx", source );
		Assert.IsFalse( result.Published );
		var diagnostic = result.Diagnostics[0];
		Assert.AreEqual( "bad.csx", diagnostic.ResourcePath );
		Assert.AreEqual( expectedCode, diagnostic.Code, diagnostic.Message );
		Assert.AreEqual( displayPath, diagnostic.FilePath );

		files.WriteAllText( "bad.csx", source );
		files.WriteAllText( "good.csx", "public class UnrelatedResource { }" );

		ResourceLoader.LoadAllGameResource( files );

		Assert.IsNotNull( Game.TypeLibrary.GetType( "UnrelatedResource" ) );
		Assert.IsNull( Game.TypeLibrary.GetType( "BadIndexer" ) );
	}
}
