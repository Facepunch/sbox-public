using Microsoft.CodeAnalysis;

namespace CompilingTests.CodeAccess;

[TestClass]
[DoNotParallelize]
public class DesktopTierAccessTests
{
	[TestMethod]
	public void ProjectConfigurationRemainsAvailableToGameCode()
	{
		var result = CodeAccessGate.Verify( """
			public static class ProjectProbe
			{
				public static string Configure()
				{
					var config = new Sandbox.DataModel.ProjectConfig
					{
						Title = "Example",
						Org = "local",
						Ident = "example",
						AI = new Sandbox.DataModel.ProjectAISettings { EnableMcpCommunication = false }
					};
					config.SetMeta( "PrimaryAsset", "scenes/start.scene" );
					return config.ToJson();
				}
			}
			""" );
		Assert.IsFalse( result.EmitFailed, result.ToString() );
		Assert.AreEqual( 0, result.Denied.Count, result.ToString() );
	}

	[DataTestMethod]
	[DataRow( "ProjectDocument", """new Sandbox.ProjectDocument( "example/.sbproj" )""" )]
	[DataRow( "ProjectCatalog", "new Sandbox.ProjectCatalog( files )" )]
	public void ProjectFileManagementRemainsHostOnly( string type, string expression )
	{
		var result = CodeAccessGate.Verify( $$"""
			public static class ProjectProbe
			{
				public static object Read( Sandbox.BaseFileSystem files ) => {{expression}};
			}
			""" );
		Assert.IsFalse( result.EmitFailed, result.ToString() );
		Assert.IsTrue( result.Denied.Any( denied => denied.Contains( type ) ), result.ToString() );
	}

	[TestMethod]
	public void ReferencingDesktopDoesNotGrantGameCodeWindowAccess()
	{
		var result = CodeAccessGate.Verify( """
			public static class WindowProbe
			{
				public static void Close( Editor.PanelWindow window ) => window.RequestClose();
			}
			""", extraReferences: [MetadataReference.CreateFromFile( typeof( Editor.PanelWindow ).Assembly.Location )] );
		Assert.IsFalse( result.EmitFailed, result.ToString() );
		Assert.IsTrue( result.Denied.Any( denied => denied.Contains( "Editor.PanelWindow" ) ), result.ToString() );
	}
}
