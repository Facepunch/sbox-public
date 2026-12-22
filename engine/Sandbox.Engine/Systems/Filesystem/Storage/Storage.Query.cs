using System.Threading;

namespace Sandbox;

public static partial class Storage
{
	public enum SortOrder
	{
		RankedByVote = 0,
		RankedByPublicationDate = 1,
		AcceptedForGameRankedByAcceptanceDate = 2,
		RankedByTrend = 3,
		FavoritedByFriendsRankedByPublicationDate = 4,
		CreatedByFriendsRankedByPublicationDate = 5,
		RankedByNumTimesReported = 6,
		CreatedByFollowedUsersRankedByPublicationDate = 7,
		NotYetRated = 8,
		RankedByTotalVotesAsc = 9,
		RankedByVotesUp = 10,
		RankedByTextSearch = 11,
		RankedByTotalUniqueSubscriptions = 12,
		RankedByPlaytimeTrend = 13,
		RankedByTotalPlaytime = 14,
		RankedByAveragePlaytimeTrend = 15,
		RankedByLifetimeAveragePlaytime = 16,
		RankedByPlaytimeSessionsTrend = 17,
		RankedByLifetimePlaytimeSessions = 18,
		RankedByLastUpdatedDate = 19,
	};

	/// <summary>
	/// Query the Steam Workshop for items
	/// </summary>
	public class Query
	{
		/// <summary>
		/// Specific workshop file IDs to query. When set, other filters are ignored
		/// and the query returns details for these specific items.
		/// </summary>
		public List<ulong> FileIds { get; set; }

		/// <summary>
		/// Tags that the item must have all of to be included in results.
		/// </summary>
		public HashSet<string> TagsRequired { get; set; } = new( StringComparer.OrdinalIgnoreCase );

		/// <summary>
		/// Tags that the item must not have any of to be included in results.
		/// </summary>
		public HashSet<string> TagsExcluded { get; set; } = new( StringComparer.OrdinalIgnoreCase );

		/// <summary>
		/// KeyValues that the item must match to be included in results.
		/// </summary>
		public Dictionary<string, string> KeyValues { get; set; } = new( StringComparer.OrdinalIgnoreCase );

		/// <summary>
		/// Search Text
		/// </summary>
		public string SearchText { get; set; }

		/// <summary>
		/// Maximum age in seconds of a Steam response. Set zero to require fresh details. With no value set, ID lookups may reuse session details.
		/// </summary>
		public int MaxCacheAge
		{
			get => maxCacheAge ?? 0;
			set => maxCacheAge = value;
		}

		// With no explicit age, ID lookups can reuse session details, including while offline.
		int? maxCacheAge;

		/// <summary>
		/// Sort order for matching items. Global searches default to vote rank. Account lists keep their source order unless a sort is specified.
		/// </summary>
		public SortOrder SortOrder
		{
			get => sortOrder ?? Storage.SortOrder.RankedByVote;
			set => sortOrder = value;
		}

		// An unspecified order preserves Steam's account list or local install order.
		SortOrder? sortOrder;

		/// <summary>
		/// Filter results to items published by this Steam ID. When set, uses
		/// a user-specific query instead of a global one.
		/// </summary>
		public SteamId Author { get; set; }

		/// <summary>
		/// Number of days to consider for rank trend calculations
		/// </summary>
		public int RankTrendDays { get; set; } = 30;

		/// <summary>
		/// Only include items the current account subscribes to. Combines with the other filters.
		/// </summary>
		public bool SubscribedOnly { get; set; }

		/// <summary>
		/// Only include items installed on this machine, including downloads without a subscription.
		/// </summary>
		public bool InstalledOnly { get; set; }

		/// <summary>
		/// Only include the current account's favourites. Author still filters by publisher.
		/// </summary>
		public bool FavouritedOnly { get; set; }

		/// <summary>
		/// Returns the first page of matching Workshop items.
		/// </summary>
		public Task<QueryResult> Run( CancellationToken token = default )
		{
			token.ThrowIfCancellationRequested();
			if ( FileIds is { Count: > 0 } )
				return QueryFilesAsync( FileIds, token, maxCacheAge );

			if ( SubscribedOnly || InstalledOnly || FavouritedOnly || Author != 0 )
				return RunAccountQueryAsync( token );

			return RunEx( "*", token );
		}

		/// <summary>
		/// Reads all pages, preserving item order and returning a failed result if Steam cannot finish the query.
		/// </summary>
		public async Task<QueryResult> RunAll( CancellationToken token = default )
		{
			return await CollectPagesAsync( await Run( token ), token );
		}

		/// <summary>
		/// The matching items we already have details for, without asking Steam - empty if we have none yet. Only for
		/// <see cref="SubscribedOnly"/> or <see cref="InstalledOnly"/> lists, null for anything else.
		/// </summary>
		internal QueryResult RunCached()
		{
			if ( FavouritedOnly || SelectLocalIds( subscribed, installed ) is not { } localIds ) return null;

			return AccountResults( localIds.Select( id => ItemsById.Find( id )?.Copy() ).OfType<QueryItem>(), localIds );
		}

		async Task<QueryResult> RunAccountQueryAsync( CancellationToken token )
		{
			var localIds = SelectLocalIds( subscribed, installed );

			if ( localIds is { Count: 0 } || (FavouritedOnly && !SteamApi.SteamClient.IsValid) )
				return new QueryResult { Failed = !SteamApi.SteamClient.IsValid };

			if ( FavouritedOnly || localIds is null )
			{
				SteamId user = FavouritedOnly ? SteamApi.SteamClient.SteamId : Author;
				if ( user.ValueUnsigned == 0 ) return new QueryResult { Failed = true };

				return await ReadUserResultsAsync( ( number, ct ) => FetchUserPageAsync( user, number, ct ), localIds, token );
			}

			var details = await QueryFilesAsync( localIds, token, maxCacheAge );
			var found = details.Items.ToDictionary( item => item.Id );
			var result = AccountResults( localIds.Select( id => found.GetValueOrDefault( id ) ?? new QueryItem { Id = id } ), localIds );
			result.Failed = details.Failed;
			result.FailedIds = details.FailedIds;
			return result;
		}

		// Null means all IDs are eligible. An empty set matches nothing.
		internal HashSet<ulong> SelectLocalIds( IReadOnlySet<ulong> subscribed, IReadOnlySet<ulong> installed )
		{
			if ( !SubscribedOnly ) return InstalledOnly ? installed.ToHashSet() : null;

			var ids = subscribed.ToHashSet();
			if ( InstalledOnly ) ids.IntersectWith( installed );
			return ids;
		}

		Task<QueryResult> FetchUserPageAsync( SteamId user, uint pageNumber, CancellationToken token )
		{
			return RunPageAsync( new
			{
				Author = (ulong)user,
				UserList = FavouritedOnly ? "favorited" : "published",
				UserPage = pageNumber,
				TagsRequired,
				TagsExcluded,
				KeyValues,
				MaxCacheAge
			}, "*", token, MaxCacheAge );
		}

		internal async Task<QueryResult> ReadUserResultsAsync( Func<uint, CancellationToken, Task<QueryResult>> fetch, HashSet<ulong> localIds, CancellationToken token = default )
		{
			var page = await ReadPage( 1, 0, token );

			// Steam applies tag filters and returns account lists newest first. Its text and key-value filters only support global queries.
			if ( localIds is null && KeyValues is not { Count: > 0 } && (!FavouritedOnly || Author == 0) && string.IsNullOrWhiteSpace( SearchText )
				&& sortOrder is null or Storage.SortOrder.RankedByPublicationDate )
				return page;

			var all = await CollectPagesAsync( page, token );
			return all.Failed ? all : AccountResults( all.Items, localIds );

			async Task<QueryResult> ReadPage( uint number, int received, CancellationToken ct )
			{
				ct.ThrowIfCancellationRequested();
				var result = await fetch( number, ct );
				if ( result.Failed ) return result;

				// Steam account lists use page numbers, even if Steam also sends a cursor.
				result.NextCursor = null;
				received += result.ResultCount;
				if ( result.ResultCount > 0 && received < result.TotalCount )
				{
					result.NextCursor = (number + 1).ToString( System.Globalization.CultureInfo.InvariantCulture );
					result.NextUserPage = nextToken => ReadPage( number + 1, received, nextToken );
				}

				return result;
			}
		}

		internal static async Task<QueryResult> CollectPagesAsync( QueryResult page, CancellationToken token )
		{
			if ( !page.HasMoreResults() ) return page;

			var items = new List<QueryItem>();
			var seen = new HashSet<ulong>();
			var cursors = new HashSet<string>();
			while ( true )
			{
				foreach ( var item in page.Items )
				{
					if ( seen.Add( item.Id ) ) items.Add( item );
				}

				if ( !page.HasMoreResults() ) break;
				if ( !cursors.Add( page.NextCursor ) ) return new QueryResult { Failed = true };

				page = await page.GetNextResults( token );
				if ( page.Failed ) return page;
			}

			return new QueryResult { Items = items, ResultCount = items.Count, TotalCount = items.Count };
		}

		internal QueryResult AccountResults( IEnumerable<QueryItem> items, HashSet<ulong> localIds )
		{
			var words = SearchText?.Split( ' ', StringSplitOptions.RemoveEmptyEntries ) ?? [];
			var matching = items.Where( item =>
				(localIds is null || localIds.Contains( item.Id )) &&
				(Author == 0 || item.Owner?.Id == Author) &&
				(TagsRequired is null || TagsRequired.All( tag => item.Tags.Contains( tag, StringComparer.OrdinalIgnoreCase ) )) &&
				(TagsExcluded is null || !TagsExcluded.Any( tag => item.Tags.Contains( tag, StringComparer.OrdinalIgnoreCase ) )) &&
				(KeyValues is null || KeyValues.All( pair => item.KeyValues.TryGetValue( pair.Key, out var value ) && value == pair.Value )) &&
				words.All( word => item.Title?.Contains( word, StringComparison.OrdinalIgnoreCase ) == true ) );

			var ordered = sortOrder switch
			{
				Storage.SortOrder.RankedByVote or Storage.SortOrder.RankedByTrend => matching.OrderByDescending( x => x.Score ),
				Storage.SortOrder.RankedByVotesUp => matching.OrderByDescending( x => x.VotesUp ),
				Storage.SortOrder.RankedByPublicationDate => matching.OrderByDescending( x => x.Created ),
				Storage.SortOrder.RankedByLastUpdatedDate => matching.OrderByDescending( x => x.Updated ),
				Storage.SortOrder.RankedByTotalUniqueSubscriptions => matching.OrderByDescending( x => x.UniqueSubscriptions ),
				Storage.SortOrder.RankedByTotalPlaytime => matching.OrderByDescending( x => x.SecondsPlayed ),
				Storage.SortOrder.RankedByLifetimePlaytimeSessions => matching.OrderByDescending( x => x.PlaytimeSessions ),
				Storage.SortOrder.RankedByNumTimesReported => matching.OrderByDescending( x => x.ReportScore ),
				_ => matching
			};

			var result = ordered.ToList();
			return new QueryResult { Items = result, ResultCount = result.Count, TotalCount = result.Count };
		}

		internal async Task<QueryResult> RunEx( string nextToken, CancellationToken token = default )
		{
			var page = await RunPageAsync( this, nextToken, token, MaxCacheAge );
			if ( page.Failed ) return page;

			if ( page.Items.Count == 0 || string.IsNullOrEmpty( page.NextCursor ) || page.NextCursor == nextToken )
				page.NextCursor = null;

			page.SourceQuery = this;
			return page;
		}
	}

	/// <summary>
	/// The results of a Steam Workshop query
	/// </summary>
	public class QueryResult
	{
		/// <summary>
		/// Number of results reported for this page.
		/// </summary>
		public int ResultCount { get; set; }

		/// <summary>
		/// Total number of results reported for the query.
		/// </summary>
		public int TotalCount { get; set; }

		/// <summary>
		/// Cursor for the next page, or null when the query is complete.
		/// </summary>
		public string NextCursor { get; set; }

		/// <summary>
		/// Items available for this page, including any available results from a partially failed batch.
		/// </summary>
		public List<QueryItem> Items { get; set; } = [];

		/// <summary>
		/// True when Steam could not complete the request.
		/// </summary>
		public bool Failed { get; internal set; }
		internal HashSet<ulong> FailedIds { get; set; }

		internal Query SourceQuery;
		internal Func<CancellationToken, Task<QueryResult>> NextUserPage;

		/// <summary>
		/// Returns true if there are more results to be fetched
		/// </summary>
		public bool HasMoreResults() => !string.IsNullOrEmpty( NextCursor );

		/// <summary>
		/// Get the next set of results from the query. Returns null if none.
		/// </summary>
		public Task<QueryResult> GetNextResults( CancellationToken token = default )
		{
			if ( !HasMoreResults() ) return null;
			if ( NextUserPage is not null ) return NextUserPage( token );
			if ( SourceQuery is null ) return null;

			return SourceQuery.RunEx( NextCursor, token );
		}
	}
}
