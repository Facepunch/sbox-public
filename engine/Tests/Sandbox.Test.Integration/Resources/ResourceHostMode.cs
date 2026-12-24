namespace ResourceTests;

/// <summary>
/// Resource identity differs by host: in tools mode (the editor, <c>SBOX_TEST_TOOLS_MODE=1</c>) a reference's GUID finds its
/// file and follows renames; elsewhere its path does. Tests of the editor's behaviour are tagged
/// <c>[TestCategory( ToolsMode )]</c> and run in a tools-mode test host of their own.
/// </summary>
internal static class ResourceHostMode
{
	public const string ToolsMode = "ToolsMode";

	/// <summary>Skip unless this test host runs the engine in tools mode.</summary>
	public static void RequireToolsMode()
	{
		if ( !Application.IsEditor )
			Assert.Inconclusive( "Needs the editor's GUID resolution: run with SBOX_TEST_TOOLS_MODE=1 (TestCategory=ToolsMode)." );
	}

	/// <summary>Skip unless this test host runs the engine as the game does.</summary>
	public static void RequireRuntime()
	{
		if ( Application.IsEditor )
			Assert.Inconclusive( "Tests the game's path-authoritative resolution: run without SBOX_TEST_TOOLS_MODE." );
	}
}
