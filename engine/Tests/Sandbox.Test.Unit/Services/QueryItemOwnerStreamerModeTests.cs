using Sandbox.Services.Players;
using System.Text.Json;

namespace ServicesTests;

// Toggles Preferences.StreamerModeSetting static state, so these tests must run serially.
[TestClass, DoNotParallelize]
public class QueryItemOwnerStreamerModeTests
{
	const ulong TestSteamId = 76561198000000011UL;

	bool _previousStreamerMode;

	[TestInitialize]
	public void Initialize()
	{
		_previousStreamerMode = Preferences.StreamerModeSetting;
	}

	[TestCleanup]
	public void Cleanup()
	{
		Preferences.StreamerModeSetting = _previousStreamerMode;
	}

	[TestMethod]
	public void OwnerNameUsesRealPublisherNameWhenStreamerModeEnabled()
	{
		Preferences.StreamerModeSetting = true;

		var alias = Sandbox.Utility.Steam.GetAnonymousName( TestSteamId );
		var item = new Storage.QueryItem
		{
			Id = 42,
			Title = "Published Game",
			Owner = new Profile { Id = TestSteamId, Name = "RealPublisher" }
		};

		Assert.AreNotEqual( "RealPublisher", alias );
		Assert.AreEqual( "RealPublisher", item.OwnerName );
		Assert.AreEqual( alias, item.Owner.Name );
		Assert.AreEqual( alias, new Friend( TestSteamId ).Name );
		Assert.AreEqual( alias, new Friend( TestSteamId ).DisplayName );
	}

	[TestMethod]
	public void DeserializedQueryItemPreservesRealOwnerNameUnderStreamerMode()
	{
		Preferences.StreamerModeSetting = true;

		const string json = """
			{
				"Id": 123,
				"Title": "Workshop Game",
				"Owner": {
					"Id": 76561198000000011,
					"Name": "WorkshopCreator"
				}
			}
			""";

		var item = JsonSerializer.Deserialize<Storage.QueryItem>( json );
		var alias = Sandbox.Utility.Steam.GetAnonymousName( TestSteamId );

		Assert.IsNotNull( item?.Owner );
		Assert.AreEqual( "WorkshopCreator", item.OwnerName );
		Assert.AreEqual( alias, item.Owner.Name );
	}

	[TestMethod]
	public void ResolveOwnerNamePrefersValidLivePersonaAndIgnoresUnknown()
	{
		Preferences.StreamerModeSetting = true;

		var owner = new Profile { Id = TestSteamId, Name = "CachedPublisher" };
		var unknownOwner = new Profile { Id = TestSteamId, Name = "[unknown]" };

		Assert.AreEqual( "UpdatedPersona", Storage.QueryItem.ResolveOwnerName( owner, "UpdatedPersona" ) );
		Assert.AreEqual( "CachedPublisher", Storage.QueryItem.ResolveOwnerName( owner, "[unknown]" ) );
		Assert.AreEqual( "CachedPublisher", Storage.QueryItem.ResolveOwnerName( owner, null ) );
		Assert.AreEqual( "CachedPublisher", Storage.QueryItem.ResolveOwnerName( owner, "" ) );
		Assert.IsNull( Storage.QueryItem.ResolveOwnerName( unknownOwner, "[unknown]" ) );
		Assert.IsNull( Storage.QueryItem.ResolveOwnerName( null, "UpdatedPersona" ) );
	}

	[TestMethod]
	public void ProjectPublisherWarningUsesRealOwnerNameUnderStreamerMode()
	{
		Preferences.StreamerModeSetting = true;

		var alias = Sandbox.Utility.Steam.GetAnonymousName( TestSteamId );
		var item = new Storage.QueryItem
		{
			Id = 999,
			Owner = new Profile { Id = TestSteamId, Name = "RealPublisher" }
		};

		var warning = Editor.ProjectPublisher.WarningFor( 999, item );

		Assert.IsNotNull( warning );
		StringAssert.Contains( warning, "RealPublisher" );
		Assert.IsFalse( warning.Contains( alias, System.StringComparison.Ordinal ), $"Warning leaked Streamer Mode alias '{alias}': {warning}" );

		var unknownItem = new Storage.QueryItem
		{
			Id = 999,
			Owner = new Profile { Id = TestSteamId, Name = "[unknown]" }
		};

		var fallbackWarning = Editor.ProjectPublisher.WarningFor( 999, unknownItem );

		Assert.IsNotNull( fallbackWarning );
		StringAssert.Contains( fallbackWarning, TestSteamId.ToString() );
	}

	[TestMethod]
	public void StreamerModeDisabledReturnsRealNamesEverywhere()
	{
		Preferences.StreamerModeSetting = false;

		var item = new Storage.QueryItem
		{
			Id = 42,
			Owner = new Profile { Id = TestSteamId, Name = "RealPublisher" }
		};

		Assert.AreEqual( "RealPublisher", item.OwnerName );
		Assert.AreEqual( "RealPublisher", item.Owner.Name );
	}
}
