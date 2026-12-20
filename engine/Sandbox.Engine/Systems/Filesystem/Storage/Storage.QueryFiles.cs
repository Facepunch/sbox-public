using System.Collections.Concurrent;
using System.Threading;

namespace Sandbox;

public static partial class Storage
{
	static ulong nextQueryId;
	static readonly ConcurrentDictionary<ulong, TaskCompletionSource<string>> pendingQueries = new();

	internal static void OnQueryCompleted( ulong requestId, string json )
	{
		if ( pendingQueries.TryRemove( requestId, out var completion ) )
			completion.TrySetResult( json );
	}

	/// <summary>
	/// Sends one query page to the Steam client or game server and returns its JSON response.
	/// </summary>
	static async Task<string> QueryAsync( object request, string cursor, CancellationToken token )
	{
		// The native query expects numeric sort orders.
		var json = System.Text.Json.JsonSerializer.Serialize( request );

		if ( !ThreadSafe.IsMainThread ) await MainThread.Wait();
		token.ThrowIfCancellationRequested();

		if ( !SteamApi.SteamClient.IsValid && !SteamNative.GameServer.IsAvailable() )
			return null;

		var id = ++nextQueryId;
		var completion = new TaskCompletionSource<string>( TaskCreationOptions.RunContinuationsAsynchronously );
		pendingQueries[id] = completion;

		try
		{
			if ( !SteamNative.Workshop.StartQuery( id, json, cursor ) ) return null;
			return await completion.Task.WaitAsync( TimeSpan.FromSeconds( 20 ), token ).ConfigureAwait( false );
		}
		catch ( TimeoutException )
		{
			token.ThrowIfCancellationRequested();
			Log.Warning( $"Steam didn't answer Workshop query {id} within 20 seconds" );
			return null;
		}
		finally
		{
			if ( pendingQueries.TryRemove( id, out _ ) )
				MainThread.Queue( () => SteamNative.Workshop.CancelQuery( id ) );
		}
	}

	const int DetailsCacheAge = 10 * 60;
	static readonly WorkshopItemCache ItemsById = new();

	/// <summary>
	/// Reads one page from Steam and caches item snapshots for later ID lookups.
	/// </summary>
	static async Task<QueryResult> RunPageAsync( object request, string cursor, CancellationToken token, int maxCacheAge )
	{
		var oldest = WorkshopItemCache.OldestResponse( maxCacheAge );
		var json = await QueryAsync( request, cursor, token ).ConfigureAwait( false );
		var page = string.IsNullOrEmpty( json ) ? null : Json.Deserialize<QueryResult>( json );
		if ( page is null ) return new QueryResult { Failed = true };

		page.Items ??= [];
		ItemsById.Store( page.Items, oldest );
		return page;
	}

	/// <summary>
	/// Replaces changed items with fresh Steam details. A failed refresh leaves them eligible for an uncached retry.
	/// </summary>
	static async Task RefreshChangedItemsAsync( IReadOnlyCollection<ulong> ids )
	{
		if ( ids.Count == 0 ) return;

		ItemsById.MarkChanged( ids );
		try
		{
			var result = await QueryFilesAsync( ids, default, 0 );
			if ( result.Failed )
				Log.Warning( "Steam couldn't refresh changed Workshop items." );
		}
		catch ( Exception e )
		{
			Log.Warning( e, "Steam couldn't refresh changed Workshop items." );
		}
	}

	/// <summary>
	/// Returns the cached item, or looks it up on Steam. Returns null if it's unavailable.
	/// Supplying <paramref name="maxCacheAge"/> always queries Steam with that age limit in seconds.
	/// </summary>
	internal static async Task<QueryItem> GetItemAsync( ulong workshopItemId, CancellationToken token = default, int? maxCacheAge = null )
	{
		if ( workshopItemId is 0 or ulong.MaxValue ) return null;
		if ( maxCacheAge is null && ItemsById.Find( workshopItemId ) is { } item ) return item.Copy();

		return (await QueryFilesAsync( [workshopItemId], token, maxCacheAge )).Items.FirstOrDefault();
	}

	/// <summary>
	/// Returns known items and fetches missing ones from Steam in batches. Unavailable items are omitted.
	/// Supplying <paramref name="maxCacheAge"/> queries Steam for every requested item with that age limit in seconds.
	/// </summary>
	internal static async Task<QueryResult> QueryFilesAsync( IReadOnlyCollection<ulong> workshopItemIds, CancellationToken token, int? maxCacheAge = null )
	{
		var requestedIds = workshopItemIds.Where( workshopItemId => workshopItemId is not (0 or ulong.MaxValue) ).Distinct().ToArray();
		var idsToFetch = maxCacheAge.HasValue ? requestedIds : requestedIds.Where( workshopItemId => ItemsById.Find( workshopItemId ) is null );

		var chunks = idsToFetch.Chunk( 50 ).ToArray();
		var pages = await Task.WhenAll( chunks.Select( chunk =>
		{
			var age = ItemsById.GetCacheAge( chunk, maxCacheAge ?? DetailsCacheAge );
			return RunPageAsync( new { FileIds = chunk, MaxCacheAge = age }, "*", token, age );
		} ) );

		var items = maxCacheAge is null
			? requestedIds.Select( id => ItemsById.Find( id )?.Copy() ).OfType<QueryItem>().ToList()
			: pages.SelectMany( page => page.Items ).Where( item => !string.IsNullOrEmpty( item.Title ) ).ToList();

		// An omitted item on a successful page may have been deleted. Only failed pages
		// are eligible for recovery from an installed copy.
		var failed = pages.Any( page => page.Failed );
		return new QueryResult
		{
			Items = items,
			ResultCount = items.Count,
			TotalCount = items.Count,
			Failed = failed,
			FailedIds = failed ? chunks.Where( ( _, i ) => pages[i].Failed ).SelectMany( ids => ids ).ToHashSet() : null
		};
	}
}
