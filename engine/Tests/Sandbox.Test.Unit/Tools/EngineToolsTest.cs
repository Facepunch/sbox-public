namespace ToolsTests;

[TestClass]
[DoNotParallelize]
public class EngineToolsTest
{
	[TestMethod]
	public void UnavailableLibraryIsRemembered()
	{
		const string library = "modeldoc_service";

		try
		{
			Editor.EngineTools.SetUnavailable( library );
			Assert.IsFalse( Editor.EngineTools.IsAvailable( library ) );
		}
		finally
		{
			Editor.EngineTools.SetAvailable( library );
		}

		Assert.IsTrue( Editor.EngineTools.IsAvailable( library ) );
	}

	[TestMethod]
	public void UnavailableNativeEditorHasPlatformAppropriateMessage()
	{
		var expected = System.OperatingSystem.IsWindows()
			? "The native editor library couldn't be loaded."
			: "Native tools aren't supported on non-Windows builds.";

		Assert.AreEqual( expected, Editor.EngineTools.GetUnavailableMessage() );
	}
}
