using Sandbox.Engine;
using Sandbox.Internal;

namespace ScriptingTests;

public partial class ScriptLoadingTests
{
	/// <summary>
	/// Scanning another addon adds its types to the published assembly instead of replacing it. Earlier types
	/// stay the same CLR types, nothing is migrated, and the new types reach the game and editor libraries.
	/// </summary>
	[TestMethod]
	public void AddingAnAddonKeepsThePublishedAssembly()
	{
		// Arrange
		var replace = context.ReplaceScriptAssembly;
		int publications = 0;
		context.ReplaceScriptAssembly = ( previous, incoming ) =>
		{
			publications++;
			return replace( previous, incoming );
		};
		var first = new MemoryFileSystem();
		var second = new MemoryFileSystem();
		try
		{
			first.WriteAllText( "first/gate.csx", "enum FirstMode { Off, On }\nclass FirstGate : Component { [Sync] public FirstMode Mode { get; set; } public int Twice( int value ) { return value * 2; } }" );
			second.WriteAllText( "second/tool.csx", "class SecondTool : Component { [Rpc.Broadcast] public void Use() { } public int Read( int value ) { return value + 3; } }" );
			ResourceLoader.LoadAllGameResource( first );
			var gate = Game.TypeLibrary.GetType( "FirstGate" ).TargetType;
			Assert.AreEqual( 1, publications );

			// Act
			ResourceLoader.LoadAllGameResource( second );

			// Assert
			Assert.IsNull( Game.Scripting.LastError, Game.Scripting.LastError?.ToString() );
			Assert.AreEqual( 0, Game.Scripting.Diagnostics.Count, string.Join( "\n", Game.Scripting.Diagnostics ) );
			Assert.AreEqual( 1, publications, "Adding an addon replaced the published assembly." );
			Assert.AreSame( gate, Game.TypeLibrary.GetType( "FirstGate" ).TargetType );
			var tool = Game.TypeLibrary.GetType( "SecondTool" )?.TargetType;
			Assert.IsNotNull( tool );
			Assert.AreSame( gate.Assembly, tool.Assembly );
			Assert.AreSame( tool, TypeLibrary.Editor.GetType( "SecondTool" )?.TargetType );
			Assert.AreEqual( 8, Game.Scripting.Run<int>( "return new SecondTool().Read( 5 );" ) );
		}
		finally
		{
			context.ReplaceScriptAssembly = replace;
			first.Dispose();
			second.Dispose();
		}
	}
}
