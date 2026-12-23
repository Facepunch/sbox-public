using Sandbox.Network;
using System.Threading;

namespace Sandbox.Services;

/// <summary>
/// Check Internet servers discovered by the menu. Quick Play can reuse recent results.
/// </summary>
internal sealed class ServerPlayerChecks( Func<uint, int, Task<bool?>> query, Func<long> clock = null )
{
	internal static readonly ServerPlayerChecks Shared = new( ServerList.QueryPlayers );

	readonly record struct Endpoint( uint Address, int Port, ulong ServerId );
	readonly Dictionary<Endpoint, bool> replies = new();
	readonly Queue<(Endpoint Key, long Expires)> expirations = new();
	readonly HashSet<Endpoint> pending = new();
	readonly SemaphoreSlim slots = new( 8 );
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
		var key = new Endpoint( server.QueryAddress, server.QueryPort, server.LobbyId );
		return successes > 0 && replies.TryGetValue( key, out var responded ) && !responded;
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

	internal async Task CheckAsync( IEnumerable<LobbyInformation> servers, bool includeEmpty = false )
	{
		ExpireReplies();
		// Limit total work across concurrent refreshes. Start with the busiest listings.
		var batch = servers.Where( x => (includeEmpty || x.Members > 0) && x.QueryAddress != 0 && x.QueryPort > 0 )
			.OrderByDescending( x => x.Members )
			.Select( x => new Endpoint( x.QueryAddress, x.QueryPort, x.LobbyId ) )
			.Where( key => !replies.ContainsKey( key ) && !pending.Contains( key ) )
			.Distinct().Take( Math.Min( 64, 128 - pending.Count ) ).ToArray();
		if ( batch.Length == 0 ) return;

		pending.UnionWith( batch );
		try
		{
			// Publish replies in completion order so one slow server can't hold up the ranking.
			await foreach ( var completed in Task.WhenEach( batch.Select( CheckOneAsync ) ) )
			{
				var (key, result) = await completed;
				if ( result is not bool responded ) continue;

				ExpireReplies();
				var before = PenaltyCount;
				replies.Add( key, responded );
				expirations.Enqueue( (key, Now + 60_000) );
				if ( responded ) successes++;
				if ( PenaltyCount != before ) revision++;
			}
		}
		finally
		{
			pending.ExceptWith( batch );
		}
	}

	async Task<(Endpoint Key, bool? Responded)> CheckOneAsync( Endpoint key )
	{
		await slots.WaitAsync();
		try
		{
			var responded = await query( key.Address, key.Port );
			if ( responded == false )
			{
				await Task.Delay( 500 );
				responded = await query( key.Address, key.Port );
			}
			return (key, responded);
		}
		finally
		{
			slots.Release();
		}
	}
}
