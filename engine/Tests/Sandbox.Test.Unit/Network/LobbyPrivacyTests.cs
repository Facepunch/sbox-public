using Sandbox.Network;

namespace NetworkTests;

// Shares LaunchArguments' static state, so the tests can't run alongside each other
[TestClass, DoNotParallelize]
public class LobbyPrivacyTests
{
	[TestCleanup]
	public void Cleanup() => LaunchArguments.Reset();

	[TestMethod]
	public void GameConfigIsKeptWhenTheMenuSaysNothing()
	{
		LaunchArguments.Reset();
		Assert.AreEqual( LobbyPrivacy.FriendsOnly, LaunchArguments.ResolvePrivacy( LobbyPrivacy.FriendsOnly ) );
		Assert.AreEqual( LobbyPrivacy.Public, LaunchArguments.ResolvePrivacy( LobbyPrivacy.Public ) );
	}

	[TestMethod]
	public void MenuPublicDoesNotOpenAFriendsOnlyGame()
	{
		LaunchArguments.Privacy = LobbyPrivacy.Public;
		Assert.AreEqual( LobbyPrivacy.FriendsOnly, LaunchArguments.ResolvePrivacy( LobbyPrivacy.FriendsOnly ) );
		Assert.AreEqual( LobbyPrivacy.Private, LaunchArguments.ResolvePrivacy( LobbyPrivacy.Private ) );
	}

	[TestMethod]
	public void MenuPrivacyClosesAPublicGame()
	{
		LaunchArguments.Privacy = LobbyPrivacy.FriendsOnly;
		Assert.AreEqual( LobbyPrivacy.FriendsOnly, LaunchArguments.ResolvePrivacy( LobbyPrivacy.Public ) );

		LaunchArguments.Privacy = LobbyPrivacy.Private;
		Assert.AreEqual( LobbyPrivacy.Private, LaunchArguments.ResolvePrivacy( LobbyPrivacy.Public ) );
	}

	[TestMethod]
	public void PrivateIsMorePrivateThanFriendsOnly()
	{
		LaunchArguments.Privacy = LobbyPrivacy.FriendsOnly;
		Assert.AreEqual( LobbyPrivacy.Private, LaunchArguments.ResolvePrivacy( LobbyPrivacy.Private ) );

		LaunchArguments.Privacy = LobbyPrivacy.Private;
		Assert.AreEqual( LobbyPrivacy.Private, LaunchArguments.ResolvePrivacy( LobbyPrivacy.FriendsOnly ) );
	}

	[TestMethod]
	[DataRow( LobbyPrivacy.Public, LobbyPrivacy.Private )]
	[DataRow( LobbyPrivacy.FriendsOnly, LobbyPrivacy.Private )]
	[DataRow( LobbyPrivacy.Public, LobbyPrivacy.FriendsOnly )]
	[DataRow( LobbyPrivacy.Private, LobbyPrivacy.Public )]
	public void EditorPrivacyOverridesDifferingRequestedPrivacy( LobbyPrivacy requested, LobbyPrivacy editorPrivacy )
	{
		var resolved = Networking.ResolveEditorLobbyPrivacy( requested, editorPrivacy, isEditor: true, out var overridden );

		Assert.AreEqual( editorPrivacy, resolved );
		Assert.IsTrue( overridden );
	}

	[TestMethod]
	[DataRow( LobbyPrivacy.Public )]
	[DataRow( LobbyPrivacy.FriendsOnly )]
	[DataRow( LobbyPrivacy.Private )]
	public void EditorPrivacyDoesNotFlagOverrideWhenMatching( LobbyPrivacy privacy )
	{
		var resolved = Networking.ResolveEditorLobbyPrivacy( privacy, privacy, isEditor: true, out var overridden );

		Assert.AreEqual( privacy, resolved );
		Assert.IsFalse( overridden );
	}

	[TestMethod]
	[DataRow( LobbyPrivacy.Public, LobbyPrivacy.Private )]
	[DataRow( LobbyPrivacy.FriendsOnly, LobbyPrivacy.Private )]
	[DataRow( LobbyPrivacy.Private, LobbyPrivacy.Public )]
	public void NonEditorPreservesRequestedPrivacy( LobbyPrivacy requested, LobbyPrivacy editorPrivacy )
	{
		var resolved = Networking.ResolveEditorLobbyPrivacy( requested, editorPrivacy, isEditor: false, out var overridden );

		Assert.AreEqual( requested, resolved );
		Assert.IsFalse( overridden );
	}
}
