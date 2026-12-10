using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Sandbox.Diagnostics;

internal static partial class Profiler
{
	// Wire is a message's compressed size, by type or received RPC method, sent once per connection. The other kinds are decoded sizes.
	internal enum NetworkKind : byte { Message, Rpc, SyncVar, Wire }

	// One name's messages between two frame boundaries, StartMs to EndMs from the capture start. A broadcast counts once.
	internal readonly record struct NetworkSample( double StartMs, double EndMs, string Name, NetworkKind Kind, bool Outbound, int Count, long Bytes );

	// By reference: callers pass the same string instance for a name, so it isn't hashed per message
	internal readonly struct NetworkKey( string name, NetworkKind kind, bool outbound ) : IEquatable<NetworkKey>
	{
		public readonly string Name = name;
		public readonly NetworkKind Kind = kind;
		public readonly bool Outbound = outbound;
		public bool Equals( NetworkKey other ) => ReferenceEquals( Name, other.Name ) && Kind == other.Kind && Outbound == other.Outbound;
		public override bool Equals( object obj ) => obj is NetworkKey other && Equals( other );
		public override int GetHashCode() => RuntimeHelpers.GetHashCode( Name ) * 8 + (int)Kind * 2 + (Outbound ? 1 : 0);
	}

	internal sealed record NetworkTotal( string Name, NetworkKind Kind, bool Outbound, int Count, long Bytes );

	// About 80 MB, minutes of a busy server's sync vars
	const int MaxNetworkSamples = 1 << 21;

	// So callers can skip building names
	internal static bool RecordsNetwork => IsRecording && _builder is not null;

	// Any thread
	internal static void RecordNetwork( NetworkKind kind, string name, int bytes, bool outbound )
	{
		if ( !IsRecording || _builder is not { } builder || name is null ) return;
		lock ( builder.NetworkLock )
		{
			ref var total = ref CollectionsMarshal.GetValueRefOrAddDefault( builder.NetworkPending, new( name, kind, outbound ), out _ );
			total.Count++;
			total.Bytes += bytes;
		}
	}

	static void FlushNetwork( Builder builder, ulong ticks )
	{
		var toMs = 1000.0 / NativeEngine.Profiler.Frequency();
		lock ( builder.NetworkLock )
		{
			ticks = Math.Max( ticks, builder.NetworkFlushed );
			var from = (builder.NetworkFlushed - builder.Start) * toMs;
			var to = (ticks - builder.Start) * toMs;
			foreach ( var (key, total) in builder.NetworkPending )
			{
				if ( builder.NetworkSamples.Count >= MaxNetworkSamples ) { builder.NetworkLost += total.Count; continue; }
				builder.NetworkSamples.Add( new( from, to, key.Name, key.Kind, key.Outbound, total.Count, total.Bytes ) );
			}
			builder.NetworkPending.Clear();
			builder.NetworkFlushed = ticks;
		}
	}

	static bool Overlaps( in NetworkSample x, double start, double end ) => x.StartMs < end && x.EndMs > start;

	// Messages by name in a time range, most bytes first, counting every frame the range touches.
	internal static NetworkTotal[] NetworkIn( Capture capture, double start, double end ) => capture.Network
		.Where( x => Overlaps( x, start, end ) )
		.GroupBy( x => (x.Name, x.Kind, x.Outbound) )
		.Select( x => new NetworkTotal( x.Key.Name, x.Key.Kind, x.Key.Outbound, x.Sum( y => y.Count ), x.Sum( y => y.Bytes ) ) )
		.OrderByDescending( x => x.Bytes ).ThenByDescending( x => x.Count ).ThenBy( x => x.Name, StringComparer.Ordinal ).ToArray();

	static void WriteNetwork( BinaryWriter writer, Capture capture )
	{
		var names = capture.Network.Select( x => x.Name ).Distinct().ToArray();
		var index = names.Select( ( x, i ) => (x, i) ).ToDictionary( x => x.x, x => x.i );
		writer.Write( capture.NetworkLost );
		writer.Write( names.Length );
		foreach ( var name in names ) WriteText( writer, name );
		writer.Write( capture.Network.Length );
		foreach ( var x in capture.Network )
		{
			writer.Write( x.StartMs ); writer.Write( x.EndMs ); writer.Write( index[x.Name] ); writer.Write( (byte)x.Kind ); writer.Write( x.Outbound ); writer.Write( x.Count ); writer.Write( x.Bytes );
		}
	}

	static (NetworkSample[] Samples, int Lost) ReadNetwork( Stream stream, double offsetMs = 0, double durationMs = double.PositiveInfinity )
	{
		using var reader = new BinaryReader( stream, Encoding.UTF8, leaveOpen: true );
		var lost = reader.ReadInt32();
		var nameCount = reader.ReadInt32();
		if ( lost < 0 || nameCount is < 0 or > 1_000_000 ) throw new InvalidDataException( "Invalid profiler capture network names." );
		var names = new string[nameCount];
		for ( int i = 0; i < nameCount; i++ ) names[i] = ReadText( reader );
		var count = reader.ReadInt32();
		if ( count is < 0 or > MaxNetworkSamples || (long)count * 34 != stream.Length - stream.Position ) throw new InvalidDataException( "Invalid profiler capture network samples." );
		var samples = new List<NetworkSample>( Math.Min( count, 1 << 16 ) );
		for ( int i = 0; i < count; i++ )
		{
			var from = reader.ReadDouble(); var to = reader.ReadDouble(); var name = reader.ReadInt32(); var kind = reader.ReadByte(); var outbound = reader.ReadBoolean(); var calls = reader.ReadInt32(); var bytes = reader.ReadInt64();
			if ( !double.IsFinite( from ) || !double.IsFinite( to ) || to < from || (uint)name >= (uint)nameCount || kind > (byte)NetworkKind.Wire || calls < 0 || bytes < 0 ) throw new InvalidDataException( "Invalid profiler capture network sample." );
			var sample = new NetworkSample( from - offsetMs, to - offsetMs, names[name], (NetworkKind)kind, outbound, calls, bytes );
			if ( Overlaps( sample, 0, durationMs ) ) samples.Add( sample );
		}
		return (samples.ToArray(), lost);
	}
}
