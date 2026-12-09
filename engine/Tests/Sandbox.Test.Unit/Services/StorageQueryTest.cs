using Sandbox;
using Sandbox.Services.Players;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace ServicesTests;

[TestClass]
public class StorageQueryTest
{
	/// <summary>
	/// An install needs a download when files are missing, Steam flags an update, or the published version is newer.
	/// </summary>
	[TestMethod]
	[DataRow( false, false, 99L, true )]
	[DataRow( true, true, 99L, true )]
	[DataRow( true, false, 101L, true )]
	[DataRow( true, false, 100L, false )]
	[DataRow( true, false, 99L, false )]
	public void WorkshopDownloadRequired( bool installed, bool flagged, long published, bool expected )
	{
		var info = new Storage.InstallInfo
		{
			InstallFolder = "workshop",
			State = (installed ? Storage.ItemState.Installed : 0) | (flagged ? Storage.ItemState.NeedsUpdate : 0),
			Timestamp = 100
		};

		var latest = new Storage.QueryItem { Updated = System.DateTimeOffset.FromUnixTimeSeconds( published ) };
		Assert.AreEqual( expected, info.NeedsDownload( latest ) );
		Assert.AreEqual( !installed || flagged, info.NeedsDownload() );
	}

	/// <summary>
	/// Storage reads the native page counts, continuation cursor and item details together.
	/// </summary>
	[TestMethod]
	public void ReadsSteamQueryPage()
	{
		var page = Json.Deserialize<Storage.QueryResult>( """
			{
				"ResultCount": 1,
				"TotalCount": 2,
				"NextCursor": "next",
				"Items": [{ "Id": 42, "Title": "Map" }]
			}
			""" );

		Assert.AreEqual( 1, page.ResultCount );
		Assert.AreEqual( 2, page.TotalCount );
		Assert.AreEqual( "next", page.NextCursor );
		Assert.AreEqual( 42UL, page.Items.Single().Id );
		Assert.IsFalse( page.Failed );
	}

	/// <summary>
	/// An explicit list containing only missing IDs yields no items even with an account filter.
	/// </summary>
	[TestMethod]
	public async Task MissingFileIds()
	{
		var query = new Storage.Query { FileIds = [0, ulong.MaxValue], FavouritedOnly = true };
		var page = await query.Run();

		Assert.AreEqual( 0, page.Items.Count );
		Assert.AreEqual( 0, page.TotalCount );
		Assert.IsFalse( page.Failed );
		Assert.IsFalse( page.HasMoreResults() );
	}

	/// <summary>
	/// An account query without a Steam client reports a failure and returns a usable empty page.
	/// </summary>
	[TestMethod]
	public async Task UnavailableFavourites()
	{
		var page = await new Storage.Query { FavouritedOnly = true }.Run();

		Assert.IsTrue( page.Failed );
		Assert.AreEqual( 0, page.Items.Count );
		Assert.IsFalse( page.HasMoreResults() );
	}

	/// <summary>
	/// Each flag restricts membership independently, including when all three are enabled.
	/// </summary>
	[TestMethod]
	[DataRow( false, false, false, "1,2,3,4,5" )]
	[DataRow( true, false, false, "1,2,3" )]
	[DataRow( false, true, false, "2,3,4" )]
	[DataRow( false, false, true, "1,3,4,5" )]
	[DataRow( true, true, false, "2,3" )]
	[DataRow( true, false, true, "1,3" )]
	[DataRow( false, true, true, "3,4" )]
	[DataRow( true, true, true, "3" )]
	public void MembershipIntersection( bool subscribed, bool installed, bool favourites, string expected )
	{
		var query = new Storage.Query { SubscribedOnly = subscribed, InstalledOnly = installed, FavouritedOnly = favourites };
		var localIds = query.SelectLocalIds( new HashSet<ulong> { 1, 2, 3 }, new HashSet<ulong> { 2, 3, 4 } );
		ulong[] steamIds = favourites ? [1, 3, 4, 5] : [1, 2, 3, 4, 5];

		var page = query.AccountResults( steamIds.Select( id => new Storage.QueryItem { Id = id } ), localIds );

		Assert.AreEqual( expected, string.Join( ",", page.Items.Select( x => x.Id ) ) );
		Assert.AreEqual( page.Items.Count, page.TotalCount );
		Assert.AreEqual( page.Items.Count, page.ResultCount );
		Assert.IsFalse( page.HasMoreResults() );
	}

	/// <summary>
	/// The first account page is available immediately. Its continuation can retry a failed request.
	/// </summary>
	[TestMethod]
	public async Task AccountPagesLoadOnDemand()
	{
		var query = new Storage.Query { Author = 42L, TagsRequired = { "addon" } };
		var requests = new List<uint>();
		var first = await query.ReadUserResultsAsync( ( number, token ) =>
		{
			requests.Add( number );
			var page = requests.Count == 2 ? new Storage.QueryResult { Failed = true } : new Storage.QueryResult
			{
				Items = [new Storage.QueryItem { Id = number }],
				NextCursor = "*",
				ResultCount = 1,
				TotalCount = 2
			};
			return Task.FromResult( page );
		}, null );

		CollectionAssert.AreEqual( new uint[] { 1 }, requests );
		Assert.AreEqual( 1UL, first.Items.Single().Id );
		Assert.AreEqual( 2, first.TotalCount );
		Assert.IsTrue( first.HasMoreResults() );
		Assert.IsTrue( (await first.GetNextResults()).Failed );

		var last = await first.GetNextResults();
		CollectionAssert.AreEqual( new uint[] { 1, 2, 2 }, requests );
		Assert.AreEqual( 2UL, last.Items.Single().Id );
		Assert.IsFalse( last.HasMoreResults() );
	}

	/// <summary>
	/// A cursor cycle must not replace a complete list with a partial result.
	/// </summary>
	[TestMethod]
	public async Task RepeatedCursorFailsTheCompleteList()
	{
		var first = new Storage.QueryResult { NextCursor = "a" };
		var second = new Storage.QueryResult { NextCursor = "b" };
		var third = new Storage.QueryResult { NextCursor = "a" };
		first.NextUserPage = _ => Task.FromResult( second );
		second.NextUserPage = _ => Task.FromResult( third );

		var result = await Storage.Query.CollectPagesAsync( first, default );

		Assert.IsTrue( result.Failed );
		Assert.IsFalse( result.HasMoreResults() );
	}

	/// <summary>
	/// Steam only supports key-value filters on global queries. Account results must still match them.
	/// </summary>
	[TestMethod]
	public async Task AccountKeyValuesMatchAcrossPages()
	{
		var query = new Storage.Query { FavouritedOnly = true, KeyValues = { ["mode"] = "coop" } };
		var result = await query.ReadUserResultsAsync( ( number, _ ) => Task.FromResult( new Storage.QueryResult
		{
			Items = [new Storage.QueryItem { Id = number, KeyValues = new() { ["mode"] = number == 1 ? "solo" : "coop" } }],
			ResultCount = 1,
			TotalCount = 2
		} ), null );

		Assert.AreEqual( 2UL, result.Items.Single().Id );
		Assert.AreEqual( 1, result.TotalCount );
		Assert.IsFalse( result.HasMoreResults() );
	}

	/// <summary>
	/// Publisher, title and tag filters can select a local favourite from a later Steam page.
	/// </summary>
	[TestMethod]
	public async Task FavouriteFromLaterPage()
	{
		var query = new Storage.Query
		{
			FavouritedOnly = true,
			InstalledOnly = true,
			Author = 42L,
			SearchText = "arena",
			TagsRequired = { "map" },
			TagsExcluded = { "hidden" },
			KeyValues = { ["mode"] = "coop" },
			SortOrder = Storage.SortOrder.RankedByVotesUp
		};

		static Storage.QueryItem Map( ulong id, long owner, int votes ) => new()
		{
			Id = id,
			Owner = new Profile { Id = owner },
			VotesUp = votes,
			Title = "Arena",
			Tags = ["Map"],
			KeyValues = new() { ["mode"] = "coop" }
		};

		var hidden = Map( 4, 42, 10 );
		hidden.Tags.Add( "hidden" );
		var page = await query.ReadUserResultsAsync( ( number, token ) => Task.FromResult( number switch
		{
			1 => new Storage.QueryResult { Items = [Map( 1, 8, 12 ), Map( 2, 42, 1 )], ResultCount = 2, TotalCount = 5 },
			2 => new Storage.QueryResult { Items = [Map( 2, 42, 1 ), Map( 3, 42, 3 ), hidden], ResultCount = 3, TotalCount = 5 },
			_ => throw new System.InvalidOperationException()
		} ), new HashSet<ulong> { 1, 2, 3, 4 } );
		CollectionAssert.AreEqual( new ulong[] { 3, 2 }, page.Items.Select( x => x.Id ).ToArray() );
		Assert.AreEqual( 2, page.TotalCount );
	}
}
