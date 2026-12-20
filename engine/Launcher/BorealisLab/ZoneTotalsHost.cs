using Borealis;
using Borealis.Backend;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Sandbox.BorealisLab;

/// <summary>
/// A render host that totals Borealis's profiler zones (<c>Zones</c>) instead of sending them to a profiler: time in each,
/// whole and less the zones inside it, over every thread and on the main thread alone (the one that made the host), so a
/// run can say where its frames go and which of it holds the frame up (<c>-zones</c>).
/// </summary>
internal sealed class ZoneTotalsHost( BackendDevice device ) : BackendRenderHost( device )
{
	sealed class Total
	{
		public long Whole, Self, MainSelf, Count;
	}

	[ThreadStatic] static Stack<(IntPtr Name, long Start, long Inner)> open;
	readonly ConcurrentDictionary<IntPtr, Total> totals = new();
	readonly int mainThread = Environment.CurrentManagedThreadId;

	public override bool ProfilesZones => true;

	public override void BeginZone( IntPtr name, uint color ) => (open ??= new()).Push( (name, Stopwatch.GetTimestamp(), 0) );

	public override void EndZone()
	{
		if ( open is not { Count: > 0 } ) return;
		var (name, start, inner) = open.Pop();
		var whole = Stopwatch.GetTimestamp() - start;
		var total = totals.GetOrAdd( name, _ => new Total() );
		Interlocked.Add( ref total.Whole, whole );
		Interlocked.Add( ref total.Self, whole - inner );
		if ( Environment.CurrentManagedThreadId == mainThread ) total.MainSelf += whole - inner;
		Interlocked.Increment( ref total.Count );
		if ( open.Count > 0 )
		{
			var parent = open.Pop();
			open.Push( parent with { Inner = parent.Inner + whole } );
		}
	}

	/// <summary>Forget what's been totalled.</summary>
	public void Clear() => totals.Clear();

	/// <summary>Each zone's time a frame over <paramref name="frames"/>, the most self time first.</summary>
	public string Describe( int frames )
	{
		var ms = 1000.0 / Stopwatch.Frequency / Math.Max( frames, 1 );
		var text = new StringBuilder( "zone                                   self ms   main ms   whole ms   calls a frame\n" );
		foreach ( var (name, t) in totals.Select( x => (Marshal.PtrToStringUTF8( x.Key ), x.Value) ).OrderByDescending( x => x.Value.Self ) )
			text.AppendLine( FormattableString.Invariant( $"{name,-38} {t.Self * ms,8:0.000} {t.MainSelf * ms,9:0.000} {t.Whole * ms,10:0.000} {t.Count / (double)Math.Max( frames, 1 ),12:0.#}" ) );
		return text.ToString();
	}
}
