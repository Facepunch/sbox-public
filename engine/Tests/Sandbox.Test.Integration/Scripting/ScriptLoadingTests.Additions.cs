using Sandbox.Engine;
using Sandbox.Internal;

namespace ScriptingTests;

public partial class ScriptLoadingTests
{
	/// <summary>
	/// Each addon gets its own assembly. Earlier types stay registered without migration,
	/// and the new types reach both the game and editor libraries.
	/// </summary>
	[TestMethod]
	public void AddingAnAddonKeepsThePublishedAssembly()
	{
		// Arrange
		var replace = context.ReplaceScriptAssembly;
		int publications = 0;
		int migrations = 0;
		context.ReplaceScriptAssembly = ( previous, incoming ) =>
		{
			publications++;
			if ( previous.Length > 0 )
			{
				migrations++;
			}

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
			Assert.AreEqual( 2, publications );
			Assert.AreEqual( 0, migrations, "Adding an addon replaced the published assembly." );
			Assert.AreSame( gate, Game.TypeLibrary.GetType( "FirstGate" ).TargetType );
			var tool = Game.TypeLibrary.GetType( "SecondTool" )?.TargetType;
			Assert.IsNotNull( tool );
			Assert.AreNotSame( gate.Assembly, tool.Assembly );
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
