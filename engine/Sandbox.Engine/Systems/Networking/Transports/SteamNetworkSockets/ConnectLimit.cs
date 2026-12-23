using System.Net;
using System.Net.Sockets;

namespace Sandbox.Network;

/// <summary>
/// How often one address can try to connect. Every try is a handshake and a ticket for us to check, and leaving and
/// coming back starts the limits on what a client can send again.
/// </summary>
internal static class ConnectLimit
{
	[ConVar( "net_connect_rate", ConVarFlags.Protected, Min = 0, Help = "How many times a second one address can try to connect, after its first 30 tries. 0 = unlimited." )]
	internal static float PerSecond { get; set; } = 2;

	// A full server's worth behind one address, after a restart, are back within seconds
	const int Burst = 30;

	// Steam has made sure an address is real before we see it, so it takes this many machines to fill
	const int MaxTracked = 10000;

	static readonly Dictionary<string, RateLimit> tries = new();
	static RealTimeUntil nextWarning;

	/// <summary>
	/// Whether to let this address try. It's an IP without its port, or a Steam identity.
	/// </summary>
	internal static bool Take( string address )
	{
		if ( PerSecond <= 0 || Key( address ) is not { } key ) return true;

		if ( tries.Count >= MaxTracked && !tries.ContainsKey( key ) ) tries.Clear();

		ref var limit = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault( tries, key, out _ );
		if ( limit.TryTake( 1, PerSecond, Burst, RealTime.NowDouble ) ) return true;

		if ( nextWarning )
		{
			nextWarning = 5;
			Log.Warning( $"Turning away {address}: it's trying to connect too often" );
		}

		return false;
	}

	/// <summary>
	/// What we count it as, null if we don't. On our own network it's likely a proxy that everyone comes through.
	/// </summary>
	static string Key( string address )
	{
		if ( string.IsNullOrEmpty( address ) ) return null;
		if ( !IPAddress.TryParse( address, out var ip ) ) return address;
		if ( ip.IsPrivate() ) return null;

		// One customer has all the addresses that start with the same 64 bits
		return ip.AddressFamily == AddressFamily.InterNetworkV6 && !ip.IsIPv4MappedToIPv6
			? Convert.ToHexString( ip.GetAddressBytes().AsSpan( 0, 8 ) )
			: address;
	}
}
