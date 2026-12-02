using System.Diagnostics;
using System.Threading;

namespace Borealis.Vulkan;

public sealed partial class Device
{
	// Keep rare memory events in a separate ring so frequent submissions cannot evict them.
	readonly (string What, long Detail, long Ticks, int Thread)[] breadcrumbs = new (string, long, long, int)[1024];
	int breadcrumbNext;
	long breadcrumbsNoted;

	/// <summary>How far back a loss report lists breadcrumbs (<see cref="Breadcrumb"/>).</summary>
	public const double BreadcrumbSeconds = 40;

	/// <summary>
	/// Record a constant event name, timestamp and calling thread for device-loss reports. Callable from any thread.
	/// </summary>
	public void Breadcrumb( string what, long detail = 0 )
	{
		var ticks = Stopwatch.GetTimestamp();
		var thread = Environment.CurrentManagedThreadId;
		lock ( breadcrumbs )
		{
			breadcrumbs[breadcrumbNext] = (what, detail, ticks, thread);
			breadcrumbNext = (breadcrumbNext + 1) % breadcrumbs.Length;
			breadcrumbsNoted++;
		}
	}

	internal long BreadcrumbsNoted
	{
		get { lock ( breadcrumbs ) return breadcrumbsNoted; }
	}

	/// <summary>List recent breadcrumbs oldest first, with their age and calling thread.</summary>
	public string DescribeBreadcrumbs()
	{
		var text = new System.Text.StringBuilder();
		var now = Stopwatch.GetTimestamp();
		var frames = Volatile.Read( ref frameThread );
		text.Append( $"breadcrumbs of the last {BreadcrumbSeconds:F0} s (frame thread {frames}):" );
		lock ( breadcrumbs )
		{
			var shown = 0;
			for ( int i = 0; i < breadcrumbs.Length; i++ )
			{
				var (what, detail, ticks, thread) = breadcrumbs[(breadcrumbNext + i) % breadcrumbs.Length];
				if ( what is null ) continue;
				var ago = Stopwatch.GetElapsedTime( ticks, now ).TotalMilliseconds;
				if ( ago > BreadcrumbSeconds * 1000 ) continue;
				text.Append( $"\n  {ago:F0} ms ago, thread {thread}{(thread == frames ? " (frame)" : "")}: {what} {detail}" );
				shown++;
			}

			if ( shown == 0 ) text.Append( " none" );
		}

		return text.ToString();
	}
}
