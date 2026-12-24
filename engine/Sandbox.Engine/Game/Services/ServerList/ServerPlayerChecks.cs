using Sandbox.Network;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Sandbox.Services;

/// <summary>
/// Check Internet servers discovered by the menu and Quick Play.
/// </summary>
internal sealed class ServerPlayerChecks( Func<uint, int, CancellationToken, Task<bool?>> query, Func<long> clock = null )
{
	internal static readonly ServerPlayerChecks Shared = new( ServerList.QueryPlayers );

	readonly record struct Endpoint( uint Address, int Port, ulong ServerId )
	{
		public Endpoint( LobbyInformation server ) : this( server.QueryAddress, server.QueryPort, server.LobbyId ) { }
	}
	readonly Dictionary<Endpoint, bool> replies = new();
	readonly Queue<(Endpoint Key, long Expires)> expirations = new();
	readonly record struct PendingQuery( Task<bool?> Request, CancellationToken Token );
	readonly Dictionary<Endpoint, PendingQuery> pending = new();
	const int IncompleteLimit = 128;
	readonly SemaphoreSlim browserSlots = new( 8 );
	readonly SemaphoreSlim quickPlaySlots = new( 4 );
	int successes;
	int revision;

	long Now => clock?.Invoke() ?? Environment.TickCount64;
	// Without a successful reply the client itself may be unable to receive player lists.
	int PenaltyCount => successes == 0 ? 0 : replies.Count - successes;

	internal int Revision
	{
		get
		{
			ExpireReplies();
			return revision;
		}
	}

	internal bool Failed( LobbyInformation server )
	{
		if ( server.QueryPort == 0 ) return false;
		ExpireReplies();
		return successes > 0 && replies.TryGetValue( new Endpoint( server ), out var responded ) && !responded;
	}

	// Stock servers put revision first and mapident last. Either value may be empty,
	// and Steam can truncate the tail, so only consider listings missing both keys.
	static bool MissingTags( LobbyInformation server ) => server.QueryPort > 0 && server.Data is { } data
		&& !data.ContainsKey( "revision" ) && !data.ContainsKey( "mapident" );

	internal bool Excluded( LobbyInformation server ) => MissingTags( server ) && Failed( server );

	/// <summary>
	/// Try ordinary matches immediately. Give incomplete listings a chance to answer before
	/// joining one, even when the player hasn't opened the browser.
	/// </summary>
	internal async IAsyncEnumerable<LobbyInformation> QuickPlayCandidates( IEnumerable<LobbyInformation> ordered,
		[EnumeratorCancellation] CancellationToken ct = default )
	{
		var matches = ordered.Where( x => !Excluded( x ) ).ToArray();
		var incomplete = matches.Where( MissingTags ).ToArray();

		// Start checks while trying ordinary matches. Keep this attempt's answers even
		// if a slow join outlasts the shared cache.
		using var attempt = CancellationTokenSource.CreateLinkedTokenSource( ct );
		var answers = StartQuickPlayChecks( incomplete, attempt.Token );
		try
		{
			foreach ( var server in matches )
			{
				if ( !MissingTags( server ) ) yield return server;
			}

			try
			{
				await Task.WhenAll( answers.Values ).WaitAsync( TimeSpan.FromSeconds( 5 ), ct );
			}
			catch ( TimeoutException )
			{
				// Only use replies already received.
			}
		}
		finally
		{
			// Stop this attempt's checks on timeout, cancellation or a successful ordinary join.
			attempt.Cancel();
		}

		foreach ( var server in incomplete )
		{
			ct.ThrowIfCancellationRequested();
			if ( answers.TryGetValue( new Endpoint( server ), out var answer ) && answer.IsCompletedSuccessfully && answer.Result == true )
				yield return server;
		}
	}

	Dictionary<Endpoint, Task<bool?>> StartQuickPlayChecks( LobbyInformation[] servers, CancellationToken ct )
	{
		ExpireReplies();
		var answers = new Dictionary<Endpoint, Task<bool?>>();
		var queued = new List<Endpoint>();
		foreach ( var key in servers.OrderByDescending( x => x.Members ).Select( x => new Endpoint( x ) ).Distinct() )
		{
			if ( key.Address == 0 ) continue;
			if ( replies.TryGetValue( key, out var cached ) )
				answers[key] = Task.FromResult<bool?>( cached );
			else if ( pending.TryGetValue( key, out var active ) && !active.Token.CanBeCanceled )
				answers[key] = active.Request;
			else
				queued.Add( key );
		}

		// Alternate busy and quiet servers so inflated counts can't take every initial
		// slot. This only changes query order, never the order we try to join.
		int busiest = 0, quietest = queued.Count - 1;
		for ( int i = 0; i < Math.Min( queued.Count, IncompleteLimit ); i++ )
		{
			var key = i % 2 == 0 ? queued[busiest++] : queued[quietest--];
			answers[key] = CheckOneAsync( key, quickPlaySlots, ct );
		}
		return answers;
	}

	// All results have the same lifetime. The browser reads Revision every frame, even without a refresh.
	void ExpireReplies()
	{
		var now = Now;
		var before = PenaltyCount;
		while ( expirations.TryPeek( out var item ) && item.Expires <= now )
		{
			expirations.Dequeue();
			replies.Remove( item.Key, out var responded );
			if ( responded ) successes--;
		}
		if ( PenaltyCount != before ) revision++;
	}

	// Browser requests run to completion. A Quick Play request may need a new owner
	// if the attempt that started it ends before Steam replies.
	bool NeedsCheck( Endpoint key ) => !replies.ContainsKey( key )
		&& (!pending.TryGetValue( key, out var active ) || active.Token.CanBeCanceled);

	internal async Task CheckAsync( IEnumerable<LobbyInformation> servers, bool includeEmpty = false, CancellationToken ct = default )
	{
		ExpireReplies();
		// Reserve room for a control even when incomplete listings fill the entire batch.
		var eligible = servers.Where( x => x.QueryAddress != 0 && x.QueryPort > 0 )
			.OrderByDescending( x => x.Members )
			.ToArray();
		var incomplete = eligible.Where( MissingTags ).ToArray();
		var regular = eligible.Where( x => !MissingTags( x ) );
		var controls = regular.Take( incomplete.Length > 0 ? 3 : 0 ).Select( x => new Endpoint( x ) ).ToArray();
		var ordinary = regular.Where( x => includeEmpty || x.Members > 0 )
			.Select( x => new Endpoint( x ) )
			.Where( NeedsCheck )
			.Distinct().Take( 64 );

		// Budget uncached listings separately so a flood can't crowd out ordinary checks.
		var tagged = controls.Where( NeedsCheck ).Concat( ordinary ).Distinct().ToArray();
		var untagged = incomplete.Select( x => new Endpoint( x ) ).Where( NeedsCheck ).Distinct().Take( IncompleteLimit ).ToArray();
		IEnumerable<Endpoint> Interleave()
		{
			for ( int i = 0; i < Math.Max( tagged.Length, untagged.Length ); i++ )
			{
				if ( i < tagged.Length ) yield return tagged[i];
				if ( i < untagged.Length ) yield return untagged[i];
			}
		}

		// Queue controls between groups, but let each free slot start the next check.
		var checks = new List<Task>();
		foreach ( var chunk in Interleave().Distinct().Chunk( 16 ) )
		{
			if ( ct.IsCancellationRequested ) break;
			if ( checks.Count > 0 ) checks.AddRange( RecheckControls() );
			checks.AddRange( chunk.Select( key => CheckOneAsync( key, browserSlots, ct ) ) );
		}
		await Task.WhenAll( checks );

		// A slow last reply may have outlived the last successful control.
		if ( checks.Count > 0 && !ct.IsCancellationRequested ) await Task.WhenAll( RecheckControls() );

		IEnumerable<Task> RecheckControls() => controls.Select( key => CheckOneAsync( key, browserSlots, ct, recheck: true ) );
	}

	// Only share requests that have actually started. A queued browser check must
	// never hold up the same endpoint in Quick Play.
	async Task<bool?> CheckOneAsync( Endpoint key, SemaphoreSlim slots, CancellationToken ct, bool recheck = false )
	{
		try
		{
			await slots.WaitAsync( ct );
		}
		catch ( OperationCanceledException ) when ( ct.IsCancellationRequested )
		{
			return null;
		}

		try
		{
			while ( !ct.IsCancellationRequested )
			{
				PendingQuery active;
				bool owner;
				lock ( pending )
				{
					ExpireReplies();
					if ( recheck && (successes > 0 || pending.ContainsKey( key )) ) return null;
					if ( replies.TryGetValue( key, out var cached ) ) return cached;
					owner = !pending.TryGetValue( key, out active ) || active.Token.IsCancellationRequested;
					if ( owner )
					{
						var token = slots == quickPlaySlots ? ct : default;
						pending[key] = active = new( QueryAsync( key, token ), token );
					}
				}

				if ( !owner )
				{
					var shared = await active.Request.WaitAsync( ct );
					if ( shared is null && active.Token.IsCancellationRequested ) continue;
					return shared;
				}

				var result = await active.Request;
				lock ( pending )
				{
					if ( pending.TryGetValue( key, out var current ) && current == active )
					{
						pending.Remove( key );
						if ( result is bool responded ) RecordReply( key, responded );
					}
				}
				return result;
			}
			return null;
		}
		catch ( OperationCanceledException ) when ( ct.IsCancellationRequested )
		{
			return null;
		}
		finally
		{
			slots.Release();
		}
	}

	void RecordReply( Endpoint key, bool responded )
	{
		ExpireReplies();
		var before = PenaltyCount;
		replies.Add( key, responded );
		expirations.Enqueue( (key, Now + 60_000) );
		if ( responded ) successes++;
		if ( PenaltyCount != before ) revision++;
	}

	async Task<bool?> QueryAsync( Endpoint key, CancellationToken ct )
	{
		try
		{
			var responded = await query( key.Address, key.Port, ct );
			if ( responded != false ) return responded;

			await Task.Delay( 500, ct );
			return await query( key.Address, key.Port, ct );
		}
		catch ( OperationCanceledException ) when ( ct.IsCancellationRequested )
		{
			return null;
		}
		catch ( Exception ex )
		{
			Log.Error( ex, "Failed to query server players" );
			return null;
		}
	}
}
