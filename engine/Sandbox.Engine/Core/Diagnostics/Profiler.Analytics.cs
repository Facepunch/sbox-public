using Sandbox.Utility;
using Native = NativeEngine.Profiler;

namespace Sandbox.Diagnostics;

internal static partial class Profiler
{
	const int DefaultMaxSpans = 256;
	const int DefaultMinimumSpanMs = 10;

	static Analytic activeAnalytic;

	/// <summary>
	/// Measure a wall-clock wait across main-thread frames. End it when the observed condition clears.
	/// The wait has its own lane so the CPU work that overlaps it keeps its actual parents.
	/// </summary>
	internal static Action StartAnalyticWait( string name )
	{
		if ( activeAnalytic is not { } analytic ) return null;
		ThreadSafe.AssertIsMainThread();
		var start = Native.Now();
		return () =>
		{
			ThreadSafe.AssertIsMainThread();
			if ( activeAnalytic == analytic && start != 0 )
				analytic.Waits.Add( (name, start, Native.Now()) );

			start = 0;
		};
	}

	/// <summary>
	/// Record CPU scopes on all threads and submit up to <paramref name="maxSpans"/> of the longest
	/// completed scopes and waits lasting at least <paramref name="minimumSpanMs"/> milliseconds.
	/// Dispose on the main thread. Set the minimum to zero to include all positive durations.
	/// Supply an elapsed clock when the event starts before the profiler can attach, as at process startup.
	/// Recording follows analytics unless <paramref name="capture"/> says otherwise; submission always does.
	/// </summary>
	internal static Analytic StartAnalytic( string name, Func<int> elapsed = null, string origin = "scope",
		int maxSpans = DefaultMaxSpans, int minimumSpanMs = DefaultMinimumSpanMs, bool? capture = null )
		=> new( name, capture ?? Api.Events.Enabled, elapsed, origin, maxSpans, minimumSpanMs );

	internal sealed class Analytic : IDisposable
	{
		readonly int maxSpans;
		readonly Func<int> elapsed;
		readonly string origin;
		readonly ulong mainThread;
		readonly int offsetMs;
		Builder builder;
		bool submitted;
		internal readonly List<(string Name, ulong Start, ulong End)> Waits = new();

		internal Api.Events.EventRecord Record { get; }

		// Callers may export labels for their own known sites. Other labels can contain filenames or player content.
		internal Func<string, string> LabelField { get; set; }

		internal Analytic( string name, bool capture, Func<int> elapsed = null, string origin = "scope",
			int maxSpans = DefaultMaxSpans, int minimumSpanMs = DefaultMinimumSpanMs )
		{
			ArgumentOutOfRangeException.ThrowIfNegativeOrZero( maxSpans );
			ArgumentOutOfRangeException.ThrowIfNegative( minimumSpanMs );

			this.maxSpans = maxSpans;
			Record = new( name );
			var timer = FastTimer.StartNew();
			this.elapsed = elapsed ?? (() => (int)timer.ElapsedMilliSeconds);
			this.origin = origin;
			if ( !capture )
			{
				Record.SetValue( "profile_status", "disabled" );
				return;
			}

			ThreadSafe.AssertIsMainThread();
			if ( activeAnalytic is not null || RecordingId != 0 )
			{
				Record.SetValue( "profile_status", "busy" );
				return;
			}

			Scratch ??= new NativeEvent[RingCapacity];
			Drain( null );
			mainThread = Native.ThreadId();
			offsetMs = this.elapsed();
			builder = new Builder
			{
				Start = Native.Now(),
				EventLimit = MaxEvents,
				MinimumSpanTicks = Native.Frequency() * (ulong)minimumSpanMs / 1000,
				PendingBudgetBytes = 32 * 1024 * 1024
			};

			activeAnalytic = this;
			try
			{
				StartRecording( builder, collector: true, intervalMs: 2 );
			}
			catch
			{
				builder.Collector = null;
				StopProfile( "failed" );
			}
		}

		/// <summary>
		/// Submit once. The supplied endpoint may precede this call, for example when joining the render thread.
		/// </summary>
		internal void Complete( int durationMs )
		{
			if ( submitted ) return;
			submitted = true;
			StopProfile( "complete", durationMs );
			Record.SetValue( "ms", durationMs );
			Record.Submit( true );
		}

		/// <summary>
		/// Finish the event at the current elapsed time.
		/// </summary>
		public void Dispose() => Complete( elapsed() );

		internal void StopProfile( string status, int? durationMs = null )
		{
			if ( builder is null ) return;
			ThreadSafe.AssertIsMainThread();
			builder.StopCollector.Set();
			builder.Collector?.Join();
			StopRecording();
			try
			{
				if ( builder.CollectorError is not null ) throw builder.CollectorError;
				if ( durationMs.HasValue )
				{
					Drain( builder );
					WriteTrace( durationMs.Value );
					if ( builder.LimitReached ) status = "limited";
				}
			}
			catch ( Exception e )
			{
				status = "failed";
				Log.Warning( e, $"Couldn't collect profiler analytic {Record.Name}" );
			}
			finally
			{
				foreach ( var state in builder.Threads.Values ) state.Spans.Dispose();
				builder.StopCollector.Dispose();
				builder = null;
				activeAnalytic = null;
				Record.SetValue( "profile_status", status );
			}
		}

		void WriteTrace( int durationMs )
		{
			var ticksPerMs = Native.Frequency() / 1000.0;
			// Both the event endpoint and exported spans use whole elapsed milliseconds.
			int ToMs( ulong tick ) => offsetMs + (int)((tick - builder.Start) / ticksPerMs);
			var longest = new PriorityQueue<(ThreadState Thread, int Index, ulong Start, ulong End), ulong>();
			int eligible = 0;

			void Consider( ThreadState thread, int index, ulong start, ulong end )
			{
				if ( end <= start || ToMs( end ) > durationMs ) return;
				var ticks = end - start;
				if ( ticks < builder.MinimumSpanTicks ) return;

				eligible++;
				var call = (thread, index, start, end);
				if ( longest.Count < maxSpans ) longest.Enqueue( call, ticks );
				else longest.EnqueueDequeue( call, ticks );
			}

			foreach ( var thread in builder.Threads.Values )
			{
				for ( int i = 0; i < thread.Spans.Count; i++ )
				{
					ref var span = ref thread.Spans[i];
					if ( !span.Incomplete ) Consider( thread, i, span.Start, span.End );
				}
			}

			for ( int i = 0; i < Waits.Count; i++ )
				Consider( null, i, Waits[i].Start, Waits[i].End );

			var calls = longest.UnorderedItems.Select( x => x.Element )
				.OrderBy( x => x.Start ).ThenBy( x => x.Index ).ToArray();
			var ids = calls.Select( ( call, i ) => (key: (call.Thread, call.Index), id: i + 1) ).ToDictionary( x => x.key, x => x.id );
			var spans = calls.Select( call =>
			{
				var (thread, index, start, end) = call;
				var id = ids[(thread, index)];
				var start_ms = ToMs( start );
				var duration_ms = ToMs( end ) - start_ms;
				if ( thread is null )
					return new { id, parent = 0, name = Waits[index].Name, lane = "wait", start_ms, duration_ms };

				var span = thread.Spans[index];
				var name = GetSite( span.Scope ).Name;
				if ( span.Label != 0 && LabelField?.Invoke( name ) is { } field )
				{
					if ( !Record.Data.TryGetValue( field, out var labels ) )
						Record.SetValue( field, labels = new Dictionary<int, string>() );

					((Dictionary<int, string>)labels)[id] = Native.GetLabel( span.Label );
				}

				int parent = 0;
				for ( int p = span.Parent; p >= 0; p = thread.Spans[p].Parent )
				{
					if ( ids.TryGetValue( (thread, p), out parent ) ) break;
				}

				return new
				{
					id,
					parent,
					name,
					lane = thread.Info.Id == mainThread ? "main" : $"worker.{thread.Info.Key}",
					start_ms,
					duration_ms
				};
			} ).ToArray();

			Record.SetValue( "profile_dropped_events", Native.DroppedEvents() - builder.DroppedAtStart );
			Record.SetValue( "trace", new { v = 1, origin, spans, dropped = eligible - spans.Length } );
		}
	}
}
