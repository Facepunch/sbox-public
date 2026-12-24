using System.Threading;
using Sandbox.SteamApi;

namespace Sandbox.Services;

/// <summary>
/// Allows access to the Steam Inventory system
/// </summary>
public static partial class Inventory
{
	static List<Item> _items = new();

	/// <summary>
	/// Whether or not the inventory has been loaded from Steam.
	/// </summary>
	internal static bool HasLoaded { get; private set; }

	/// <summary>
	/// All of the items the user has in their inventory
	/// </summary>
	public static IReadOnlyCollection<Item> Items => _items.AsReadOnly();

	/// <summary>
	/// Steamworks serialized inventory proofs expire after one hour (<c>ISteamInventory::SerializeResult</c>).
	/// Refresh before sending <see cref="UserInfo"/> once our proof is older than this.
	/// </summary>
	internal static readonly TimeSpan BlobMaxAge = TimeSpan.FromMinutes( 45 );

	/// <summary>
	/// Maximum time a connection handshake waits for a stale inventory proof to refresh before
	/// falling back to the existing blob.
	/// </summary>
	internal static readonly TimeSpan HandshakeRefreshTimeout = TimeSpan.FromSeconds( 5 );

	static readonly TimeSpan RefreshResultTimeout = TimeSpan.FromSeconds( 15 );
	static readonly Lock _refreshLock = new();
	static Task<bool> _inFlightRefresh;
	static long _refreshGeneration;
	static TimeSpan? _blobRefreshedAt;

	static TimeSpan DefaultMonotonicTime() => TimeSpan.FromMilliseconds( Environment.TickCount64 );

	internal static Func<TimeSpan> GetMonotonicTime = DefaultMonotonicTime;
	internal static Func<CancellationToken, Task<bool>> RefreshBlobAction;

	/// <summary>
	/// Get the user's inventory. This is called on startup - and shouldn't really need to be
	/// called again unless the user buys something. Returns a list of items added since the last refresh.
	/// An unsuccessful Steam result returns no new items and preserves the last successful inventory.
	/// </summary>
	[ConCmd( "inv_refresh", ConVarFlags.Protected )]
	internal static async Task<Item[]> Refresh( CancellationToken token = default )
	{
		var (_, added) = await RefreshWithResultAsync( token );
		return added;
	}

	static async Task<(bool Refreshed, Item[] Added)> RefreshWithResultAsync( CancellationToken token )
	{
		if ( !SteamClient.IsValid ) return (false, Array.Empty<Item>());

		using var result = SteamNative.Inventory.GetAllItems();
		if ( result.IsNull ) return (false, Array.Empty<Item>());

		if ( await ReadItemsAsync( result, RefreshResultTimeout, token ) is not { } read ) return (false, Array.Empty<Item>());

		var wasLoaded = HasLoaded;
		var previousIds = _items.Select( x => x.ItemId ).ToHashSet();
		var items = read.Select( x => new Item( x ) ).ToList();

		// This can run on the thread pool, so swap in a whole list rather than editing the one being read
		var serialized = result.Serialize();
		if ( serialized is not null )
		{
			SetCurrentBlob( serialized );
		}
		else if ( !wasLoaded )
		{
			CurrentBlob = Array.Empty<byte>();
		}

		_items = items;
		HasLoaded = true;

		// The initial load isn't a purchase, but an already loaded empty inventory can gain new items.
		var added = !wasLoaded ? Array.Empty<Item>() : items.Where( x => !previousIds.Contains( x.ItemId ) ).ToArray();
		return (serialized is not null, added);
	}

	internal static void SetCurrentBlob( byte[] blob )
	{
		lock ( _refreshLock )
		{
			CurrentBlob = blob ?? Array.Empty<byte>();
			_blobRefreshedAt = GetMonotonicTime();
		}
	}

	internal static bool IsBlobFresh( TimeSpan maxAge )
	{
		lock ( _refreshLock )
		{
			return IsBlobFreshLocked( maxAge );
		}
	}

	static bool IsBlobFreshLocked( TimeSpan maxAge )
	{
		if ( _blobRefreshedAt is not { } refreshedAt )
			return false;

		var age = GetMonotonicTime() - refreshedAt;
		return age >= TimeSpan.Zero && age < maxAge;
	}

	/// <summary>
	/// Ensures <see cref="CurrentBlob"/> was refreshed within <paramref name="maxAge"/> before sending
	/// <see cref="UserInfo"/> during a connection handshake. Concurrent callers coalesce onto a single
	/// in-flight refresh, and timeouts or Steam errors fall back to the existing blob without blocking join.
	/// </summary>
	internal static async Task<bool> EnsureFreshBlobAsync( TimeSpan? maxAge = null, TimeSpan? timeout = null, CancellationToken token = default )
	{
		var effectiveMaxAge = maxAge ?? BlobMaxAge;
		if ( IsBlobFresh( effectiveMaxAge ) )
			return true;

		var refreshAction = RefreshBlobAction;
		if ( refreshAction is null && (Application.IsDedicatedServer || Application.IsUnitTest || !SteamClient.IsValid) )
			return false;

		Task<bool> refreshTask;
		lock ( _refreshLock )
		{
			if ( IsBlobFreshLocked( effectiveMaxAge ) )
				return true;

			if ( _inFlightRefresh is null || _inFlightRefresh.IsCompleted )
			{
				var generation = ++_refreshGeneration;
				_inFlightRefresh = RunInFlightRefreshAsync( refreshAction, generation );
			}

			refreshTask = _inFlightRefresh;
		}

		var effectiveTimeout = timeout ?? HandshakeRefreshTimeout;
		try
		{
			return await refreshTask.WaitAsync( effectiveTimeout, token );
		}
		catch ( TimeoutException )
		{
			Log.Warning( $"Timed out waiting {effectiveTimeout.TotalSeconds:0.#}s to refresh Steam inventory proof; using cached blob" );
			return false;
		}
		catch ( OperationCanceledException ) when ( token.IsCancellationRequested )
		{
			return false;
		}
	}

	static async Task<bool> RunInFlightRefreshAsync( Func<CancellationToken, Task<bool>> refreshAction, long generation )
	{
		try
		{
			if ( refreshAction is not null )
				return await refreshAction( CancellationToken.None );

			var (refreshed, _) = await RefreshWithResultAsync( CancellationToken.None );
			return refreshed;
		}
		catch ( Exception e )
		{
			Log.Warning( e, "Failed to refresh Steam inventory proof; using cached blob" );
			return false;
		}
		finally
		{
			lock ( _refreshLock )
			{
				if ( _refreshGeneration == generation )
					_inFlightRefresh = null;
			}
		}
	}

	internal static void ResetBlobStateForTests()
	{
		lock ( _refreshLock )
		{
			_refreshGeneration++;
			_inFlightRefresh = null;
			_blobRefreshedAt = null;
			CurrentBlob = Array.Empty<byte>();
			GetMonotonicTime = DefaultMonotonicTime;
			RefreshBlobAction = null;
		}
	}

	/// <summary>
	/// That last serialized inventory proof for the local user, sent as part of UserInfo during connection
	/// </summary>
	internal static byte[] CurrentBlob { get; private set; } = Array.Empty<byte>();

	/// <summary>
	/// Returns true if we have this item
	/// </summary>
	public static bool HasItem( int inventoryDefinitionId )
	{
		return _items.Any( x => x.DefinitionId == inventoryDefinitionId );
	}

	internal static async Task<bool> CheckOut( List<ItemDefinition> cart )
	{
		if ( cart is not { Count: > 0 } || !SteamClient.IsValid ) return false;

		var ids = cart.Select( x => x.Id ).ToArray();
		ulong call;
		unsafe
		{
			fixed ( int* definitions = ids )
			{
				call = SteamNative.Inventory.StartPurchase( definitions, ids.Length );
			}
		}

		if ( !await SteamCalls.GetResultAsync( call, SteamNative.Inventory.GetPurchaseResult ) )
			return false;

		FastTimer timer = FastTimer.StartNew();

		Log.Info( $"Waiting for new items.." );

		while ( true )
		{
			await Task.Delay( 500 );

			var newItems = await Refresh();
			if ( newItems.Length > 0 )
			{
				foreach ( var item in newItems )
				{
					Log.Info( $"Got item {item.ItemId} ({item.Definition?.Name})" );
				}

				return true;
			}

			if ( timer.ElapsedSeconds > 20 )
			{
				Log.Warning( "Checkout timed out waiting for new items. Purchase may have been cancelled, or items may appear shortly." );
				return false;
			}
		}
	}
}
