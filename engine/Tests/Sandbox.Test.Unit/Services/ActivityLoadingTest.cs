using Sandbox;

namespace ServicesTests;

[TestClass]
[DoNotParallelize]
public class ActivityLoadingTest
{
	[TestInitialize]
	public void Reset()
	{
		Api.Activity.CurrentLoad?.End( "superseded" );
		Api.Activity.LoadBegin( "reset", false ).End( "success" );
		Api.Activity.AcknowledgeCompletedLoad( Api.Activity.PeekCompletedLoad( "reset" ).Load );
		Api.Activity.CancelRequest( Api.Activity.PendingRequest );
		Api.Activity.LoadBegin( "reset", false ).End( "cancel" );
	}

	[TestMethod]
	public void RunExcludesMenusAndCountsDistinctGames()
	{
		var run = new Api.Activity.GameplayRun();
		Assert.IsFalse( run.Change( null, 600 ) );
		Assert.IsFalse( run.ReachedFiveMinutes( 600 ) );
		Assert.IsTrue( run.Change( "facepunch.sandbox#42", 610 ) );
		Assert.IsFalse( run.Change( null, 710 ) );
		Assert.IsFalse( run.Change( "Facepunch.Sandbox#43", 900 ) );
		Assert.AreEqual( 1, run.GameCount );
		Assert.IsFalse( run.Change( "org.other", 1000 ) );
		Assert.AreEqual( 2, run.GameCount );
		Assert.AreEqual( "facepunch.sandbox", run.FirstGame );
		Assert.AreEqual( 610d, run.FirstGameAt.Value );
		Assert.IsFalse( run.ReachedFiveMinutes( 1099 ) );
		Assert.IsTrue( run.ReachedFiveMinutes( 1100 ) );
		run.Change( null, 1110 );
		Assert.AreEqual( 310d, run.PlaySeconds );
		Assert.IsFalse( run.ReachedFiveMinutes( 1500 ) );
		run.Reset();
		Assert.IsNull( run.FirstGame );
		Assert.AreEqual( 0, run.GameCount );
		Assert.IsFalse( run.ReachedFiveMinutes( 1500 ) );
	}

	[TestMethod]
	public void MenuSceneDoesNotPublishAGameplayLoad()
	{
		Api.Activity.GameRequested( new( "menu", "org.game" ) );
		Api.Activity.LoadBegin( "org.game", false, menu: true ).End( "success" );
		Assert.IsNull( Api.Activity.CurrentLoad );
		Assert.IsNull( Api.Activity.PeekCompletedLoad( "org.game" ).Load );

		Api.Activity.LoadBegin( "org.game", false ).End( "success" );
		Assert.IsNotNull( Api.Activity.PeekCompletedLoad( "org.game" ).Load );
	}

	[TestMethod]
	public void LoadCarriesTheRequestThatStartedIt()
	{
		Api.Activity.GameRequested( new( "menu", "org.game", "library", Via: "play" ) );

		var load = Api.Activity.LoadBegin( "org.game#12", false );

		Assert.AreEqual( "library", load.Origin.Surface );
		Assert.AreEqual( "play", load.Origin.Via );
	}

	[TestMethod]
	public void WebsiteReferrerSurvivesLoadingAndHeartbeatRetry()
	{
		Api.Activity.GameRequested( new( "web", "org.game", Referrer: "www.youtube.com" ) );
		Api.Activity.GameRequested( new( "quickplay" ), replace: false );
		var load = Api.Activity.LoadBegin( "org.game#12", true );
		Assert.AreEqual( "youtube.com", load.Origin.ToData()["referrer"] );
		load.End( "success" );
		var first = Api.Activity.PeekCompletedLoad( "org.game" );
		Assert.AreEqual( "youtube.com", first.Origin.ToData()["referrer"] );
		Assert.AreSame( first.Origin, Api.Activity.PeekCompletedLoad( "org.game" ).Origin );
	}

	[TestMethod]
	public void WebsiteReferrerDoesNotLeakIntoAnotherGame()
	{
		Api.Activity.GameRequested( new( "web", "org.first", Referrer: "youtube.com" ) );
		Api.Activity.GameRequested( new( "server", "org.second" ), replace: false );
		Assert.IsFalse( Api.Activity.LoadBegin( "org.second", true ).Origin.ToData().ContainsKey( "referrer" ) );
	}

	[TestMethod]
	public void WebsiteReferrersAcceptOnlyExternalHostnames()
	{
		Assert.AreEqual( "youtube.com", Api.Activity.NormalizeWebReferrer( "WWW.YouTube.com." ) );
		foreach ( var value in new[] { null, "", "https://youtube.com/watch?v=secret", "youtube.com -console", "youtube.com/path", "youtube.com?token=secret", "127.0.0.1", "localhost", "sbox.game", "asset.sbox.game", "a..com", "-a.com", "a-.com", new string( 'a', 64 ) + ".com" } )
			Assert.IsNull( Api.Activity.NormalizeWebReferrer( value ) );
		Assert.IsFalse( new Api.Activity.Origin( "friend", Referrer: "youtube.com" ).ToData().ContainsKey( "referrer" ) );
		Assert.IsFalse( new Api.Activity.Origin( "web" ).ToData().ContainsKey( "referrer" ) );
	}

	[TestMethod]
	public void GenericRequestDoesNotReplaceTheMenus()
	{
		Api.Activity.GameRequested( new( "menu", "org.game", "home" ) );
		Api.Activity.GameRequested( new( "console", "org.game" ), replace: false );

		Assert.AreEqual( "menu", Api.Activity.LoadBegin( "org.game", false ).Origin.Kind );
	}

	[TestMethod]
	public void QuickplayKeepsTheSelectionSourceAndLoadRoute()
	{
		Api.Activity.GameRequested( new( "quickplay", "org.game", "search", Via: "quickplay" ), replace: false );
		var origin = Api.Activity.LoadBegin( "org.game", true ).Origin;
		Assert.AreEqual( "search", origin.Source );
		Assert.AreEqual( "quickplay", origin.ToData()["kind"] );
		Assert.AreEqual( "quickplay", new Api.Activity.Origin( "quickplay" ).Source );
	}

	[TestMethod]
	public void LobbyJoinKeepsTheMenusOrigin()
	{
		Api.Activity.GameRequested( new( "menu", "org.game", "home", Via: "gamepage-join" ) );
		Api.Activity.GameRequested( new( "quickplay" ), replace: false );

		Assert.AreEqual( "gamepage-join", Api.Activity.LoadBegin( "org.game", true ).Origin.Via );
	}

	[TestMethod]
	public void RequestForAnotherGameIsReplaced()
	{
		Api.Activity.GameRequested( new( "menu", "org.first", "home" ) );
		Api.Activity.GameRequested( new( "menu", "org.second" ), replace: false );

		Assert.AreEqual( "org.second", Api.Activity.LoadBegin( "org.second", false ).Origin.Ident );
	}

	[TestMethod]
	public void RequestIsUsedOnce()
	{
		Api.Activity.GameRequested( new( "friend" ) );
		Api.Activity.LoadBegin( "org.game", true ).End( "cancel" );

		Assert.IsNull( Api.Activity.LoadBegin( "org.game", false ).Origin );
	}

	[TestMethod]
	public void RestartedJoinKeepsItsOrigin()
	{
		Api.Activity.GameRequested( new( "friend" ) );
		Api.Activity.LoadBegin( "org.game", true ).End( "cancel" );

		Assert.AreEqual( "friend", Api.Activity.LoadBegin( "org.game", true ).Origin?.Kind );
	}

	[TestMethod]
	public void SuccessfulLoadSurvivesFailedHeartbeatsUntilAcknowledged()
	{
		Api.Activity.GameRequested( new( "menu", "org.game", "search" ) );
		var load = Api.Activity.LoadBegin( "org.game#12", false );
		load.Stage( "install" );
		load.Downloaded( 1000, 4, 1.5 );
		Api.Activity.LoadFinished();

		Assert.IsNull( Api.Activity.PeekCompletedLoad( "org.other" ).Load );

		var (data, origin) = Api.Activity.PeekCompletedLoad( "ORG.GAME" );
		Assert.AreEqual( "success", data["outcome"] );
		Assert.AreEqual( 1000L, data["bytes"] );
		Assert.AreEqual( "search", origin.Surface );

		Assert.AreSame( data, Api.Activity.PeekCompletedLoad( "org.game" ).Load );
		Api.Activity.AcknowledgeCompletedLoad( data );
		Assert.IsNull( Api.Activity.PeekCompletedLoad( "org.game" ).Load );
	}

	[TestMethod]
	public void NewLoadSupersedesTheRunningOne()
	{
		var first = Api.Activity.LoadBegin( "org.first", false );
		var second = Api.Activity.LoadBegin( "org.second", false );

		Assert.IsTrue( first.Ended );
		Assert.AreSame( second, Api.Activity.CurrentLoad );
	}

	[TestMethod]
	public void EndedLoadIgnoresLaterStages()
	{
		var load = Api.Activity.LoadBegin( "org.game", false );
		Api.Activity.LoadAbandoned( "Map not found" );

		load.Stage( "scene" );
		Api.Activity.LoadFinished();

		Assert.IsNull( Api.Activity.CurrentLoad );
		Assert.IsNull( Api.Activity.PeekCompletedLoad( "org.game" ).Load );
	}

	[TestMethod]
	public void FailedConnectionDoesNotAttributeTheNextServerJoinToAFriend()
	{
		Api.Activity.GameRequested( new( "friend" ) );
		Api.Activity.CancelRequest( Api.Activity.PendingRequest );
		Api.Activity.GameRequested( new( "server" ), replace: false );
		Assert.AreEqual( "server", Api.Activity.LoadBegin( "org.game", true ).Origin.Kind );
	}

	[TestMethod]
	public void AnOlderConnectionFailureDoesNotClearANewerRequest()
	{
		Api.Activity.GameRequested( new( "friend" ) );
		var old = Api.Activity.PendingRequest;
		Api.Activity.GameRequested( new( "invite" ) );
		Api.Activity.CancelRequest( old );
		Assert.AreEqual( "invite", Api.Activity.LoadBegin( "org.game", true ).Origin.Kind );
	}

	[TestMethod]
	public void AnOlderHeartbeatDoesNotAcknowledgeANewerLoad()
	{
		Api.Activity.LoadBegin( "org.game", false ).End( "success" );
		var old = Api.Activity.PeekCompletedLoad( "org.game" ).Load;
		Api.Activity.LoadBegin( "org.game", false ).End( "success" );
		var latest = Api.Activity.PeekCompletedLoad( "org.game" ).Load;
		Api.Activity.AcknowledgeCompletedLoad( old );
		Assert.AreSame( latest, Api.Activity.PeekCompletedLoad( "org.game" ).Load );
	}
}
