using System.Threading;
using System.Threading.Tasks;

namespace Borealis.Slang.Native;

/// <summary>
/// Runs one Slang request per job on a thread that owns its session. Jobs never wait on other jobs in the queue.
/// Idle workers retire after <see cref="IdleTimeout"/>, keeping one thread and session available.
/// </summary>
internal static class SlangWorkers
{
	static readonly List<(Action Job, Action Cancel, CompilePriority Priority)> queue = new();
	static readonly List<Thread> live = new();
	static int threads, waiting, running;
	static bool yields = true, closed;

	static SlangWorkers() => AppDomain.CurrentDomain.ProcessExit += ( _, _ ) => Close( ExitWait );

	/// <summary>How long an exiting process waits for the compiles still running (<see cref="Close"/>).</summary>
	static readonly TimeSpan ExitWait = TimeSpan.FromSeconds( 30 );

	/// <summary>
	/// Run urgent jobs below normal priority by default so frame work can run first. During loading the host can raise
	/// urgent jobs to normal priority. Background jobs stay below normal until promoted. Linux workers keep their nice value.
	/// </summary>
	internal static bool Yield
	{
		get
		{
			lock ( queue ) return yields;
		}
		set
		{
			lock ( queue )
			{
				if ( yields == value ) return;
				yields = value;
				foreach ( var thread in live ) thread.Priority = runningJobs.TryGetValue( thread, out var job ) ? PriorityFor( job ) : Priority;
			}
		}
	}

	static ThreadPriority Priority => yields ? ThreadPriority.BelowNormal : ThreadPriority.Normal;

	/// <summary>A thread's priority while it runs a job of <paramref name="job"/>'s: below normal for a background one, else <see cref="Priority"/>. Under the queue's lock.</summary>
	static ThreadPriority PriorityFor( CompilePriority job ) => job is { Urgent: false } ? ThreadPriority.BelowNormal : Priority;

	// The priority of the job each compile thread is running, by thread (null: urgent). Under the queue's lock
	static readonly Dictionary<Thread, CompilePriority> runningJobs = new();

	/// <summary>
	/// <paramref name="priority"/> became urgent (<see cref="CompilePriority.Urgent"/>): a thread running one of its jobs as a
	/// background one is raised to <see cref="Priority"/>. Its jobs still queued already go first.
	/// </summary>
	internal static void Raised( CompilePriority priority )
	{
		lock ( queue )
		{
			foreach ( var (thread, job) in runningJobs )
			{
				if ( ReferenceEquals( job, priority ) ) thread.Priority = Priority;
			}
		}
	}

	/// <summary>Whether this is a compile thread: only these make, use and destroy Slang sessions (<see cref="SlangApi.Rent"/>).</summary>
	[ThreadStatic] static bool compileThread;

	/// <summary>Whether the calling thread is a compile thread.</summary>
	internal static bool OnCompileThread => compileThread;

	/// <summary>
	/// How long a compile thread waits for a job before it ends (all but the last). Set, it applies to the threads already
	/// waiting too: they wait again from then for the new time.
	/// </summary>
	internal static TimeSpan IdleTimeout
	{
		get
		{
			lock ( queue ) return idleTimeout;
		}
		set
		{
			lock ( queue )
			{
				idleTimeout = value;
				Monitor.PulseAll( queue );
			}
		}
	}

	static TimeSpan idleTimeout = TimeSpan.FromSeconds( 30 );

	/// <summary>Keep one idle compiler ready for the next shader. Panel apps can release the last session too.</summary>
	internal static bool KeepWarm
	{
		get { lock ( queue ) return keepWarm; }
		set
		{
			lock ( queue )
			{
				keepWarm = value;
				Monitor.PulseAll( queue );
			}
		}
	}
	static bool keepWarm = true;

	// Budget for the session and temporary allocations of a complex variant. The editor leaves one
	// logical processor for interactive work and always allows one compile to make progress.
	internal const long BytesPerWorker = 384L << 20;
	internal static Func<long> EditorMemoryBudget { get; set; }

	internal static int EditorLimit( int processors, long budget ) =>
		(int)Math.Clamp( budget / BytesPerWorker, 1, Math.Max( 1, processors - 1 ) );

	// Throttle jobs, not MaxSessions: a worker waiting to rent a session must never be blocked
	// by an idle worker that owns one. Only the owning thread can release a session.
	internal static int WorkerLimit
	{
		get
		{
			lock ( queue ) return Limit();
		}
	}

	static int lastLimit;

	static int Limit()
	{
		if ( EditorMemoryBudget is not { } budget ) return SlangApi.MaxSessions;

		var limit = EditorLimit( SlangApi.MaxSessions, budget() );
		// Wake idle owners to release surplus sessions or to help with an existing backlog.
		if ( limit != lastLimit && waiting > 0 ) Monitor.PulseAll( queue );
		lastLimit = limit;
		return limit;
	}

	/// <summary>Compile threads alive now, for tests.</summary>
	internal static int Threads
	{
		get
		{
			lock ( queue ) return threads;
		}
	}

	/// <summary>Whether a compile is queued or running.</summary>
	internal static bool Busy
	{
		get
		{
			lock ( queue ) return queue.Count > 0 || running > 0;
		}
	}

	/// <summary>What compile threads spent on the jobs one flow queued (<see cref="Spent"/>), in <see cref="System.Diagnostics.Stopwatch"/> ticks.</summary>
	public sealed class Tally
	{
		/// <summary>Jobs run.</summary>
		public int Jobs;

		/// <summary>Time running them.</summary>
		public long Ticks;

		/// <summary>Time in each <see cref="CompilePhase"/>, added by whoever times the phases (nested phases count in each).</summary>
		public readonly long[] Phases = new long[Enum.GetValues<CompilePhase>().Length];

		/// <summary>The tally this one's counts are also added to.</summary>
		public Tally Parent;
	}

	/// <summary>Where jobs this flow queues are counted; null counts nothing.</summary>
	public static readonly AsyncLocal<Tally> Spent = new();

	/// <summary>The <see cref="Spent"/> of the job running on this compile thread.</summary>
	[ThreadStatic] public static Tally Current;

	// Capture the caller when queuing. Only package updates acquire a loading screen,
	// and they must still own that same screen when the worker starts.
	internal readonly record struct ClientCompile( bool FromGameCode = false, Func<IDisposable> BeginLoad = null )
	{
		internal IDisposable Enter()
		{
			if ( BeginLoad is not null )
				return BeginLoad() ?? throw new ShaderCompileException( null, "The package loading screen closed before shader conversion." );

			if ( RestrictClientCompiles && !FromGameCode )
				throw new ShaderCompileException( null, "Runtime shader compilation requires an explicit request from game code." );

			return null;
		}
	}

	internal static readonly AsyncLocal<ClientCompile> Client = new();
	internal static volatile bool RestrictClientCompiles;

	/// <summary>Run <paramref name="job"/> on a compile thread, in the order <paramref name="priority"/> (null: urgent) puts it.</summary>
	public static Task<T> Run<T>( Func<T> job, CompilePriority priority )
	{
		var done = new TaskCompletionSource<T>( TaskCreationOptions.RunContinuationsAsynchronously );
		var spent = Spent.Value;
		var client = Client.Value;
		Enqueue( () =>
		{
			var started = spent is null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
			Current = spent;
			try
			{
				T result;
				using ( client.Enter() ) result = job();
				done.SetResult( result );
			}
			catch ( Exception e )
			{
				done.SetException( e );
			}
			finally
			{
				Current = null;
				var ticks = System.Diagnostics.Stopwatch.GetTimestamp() - started;
				for ( var t = spent; t is not null; t = t.Parent )
				{
					Interlocked.Increment( ref t.Jobs );
					Interlocked.Add( ref t.Ticks, ticks );
				}
			}
		}, () => done.TrySetCanceled(), priority );
		return done.Task;
	}

	static void Enqueue( Action job, Action cancel, CompilePriority priority )
	{
		Thread start = null;
		lock ( queue )
		{
			if ( closed )
			{
				cancel();
				return;
			}

			queue.Add( (job, cancel, priority) );
			if ( waiting > 0 ) Monitor.Pulse( queue );

			if ( queue.Count > waiting ) start = NewWorkerIfNeeded( Limit() );
		}
		start?.Start();
	}

	// Under the queue lock. Count workers that have started but haven't taken their first job yet.
	static Thread NewWorkerIfNeeded( int limit )
	{
		if ( threads >= limit || threads >= running + queue.Count ) return null;
		var thread = new Thread( Work ) { IsBackground = true, Priority = Priority, Name = "Slang compile" };
		threads++;
		live.Add( thread );
		return thread;
	}

	static void Work()
	{
		compileThread = true;
		LowerPriorityOnLinux();

		while ( true )
		{
			Action job;
			Thread start = null;
			lock ( queue )
			{
				while ( true )
				{
					// Keep the session alive during process shutdown.
					if ( closed )
					{
						Monitor.Wait( queue );
						continue;
					}

					var limit = Limit();
					if ( EditorMemoryBudget is not null && threads > limit )
					{
						// Let active jobs drain. Otherwise a continuous backlog can keep Slang busy
						// indefinitely and prevent the idle owners from releasing their sessions.
						if ( Retire( limit ) )
						{
							if ( threads == limit && queue.Count > 0 ) Monitor.PulseAll( queue );
							return;
						}
					}
					else if ( queue.Count > 0 )
					{
						// Memory may have recovered with a full queue and no further submissions.
						if ( EditorMemoryBudget is not null ) start = NewWorkerIfNeeded( limit );
						break;
					}

					waiting++;
					var woken = Monitor.Wait( queue, idleTimeout );
					waiting--;
					if ( woken || queue.Count > 0 || closed ) continue;

					if ( Retire( keepWarm ? 1 : 0 ) ) return;
				}

				var next = Next( queue );
				job = queue[next].Job;
				var priority = queue[next].Priority;
				queue.RemoveAt( next );
				running++;
				runningJobs[Thread.CurrentThread] = priority;
				var wanted = PriorityFor( priority );
				if ( Thread.CurrentThread.Priority != wanted ) Thread.CurrentThread.Priority = wanted;
			}

			try
			{
				start?.Start();
				job();
			}
			finally
			{
				lock ( queue )
				{
					running--;
					runningJobs.Remove( Thread.CurrentThread );
					if ( closed || (EditorMemoryBudget is not null && running == 0 && threads > Limit()) )
						Monitor.PulseAll( queue );
				}
			}
		}
	}

	// Slang only permits destruction on the owning thread, with no sessions in use.
	static bool Retire( int keep )
	{
		if ( threads <= keep || !SlangApi.DestroyOwn( keep ) ) return false;
		threads--;
		live.Remove( Thread.CurrentThread );
		return true;
	}

	/// <summary>
	/// Which of the jobs queued (at least one) a thread takes next: the oldest urgent one, else the oldest background one that
	/// leads (<see cref="CompilePriority.Leads"/>), else the oldest.
	/// </summary>
	internal static int Next( IReadOnlyList<(Action Job, Action Cancel, CompilePriority Priority)> jobs )
	{
		var leading = -1;
		for ( int i = 0; i < jobs.Count; i++ )
		{
			if ( jobs[i].Priority is not { } priority || priority.Urgent ) return i;
			if ( leading < 0 && priority.Leads ) leading = i;
		}

		return Math.Max( leading, 0 );
	}

	/// <summary>
	/// Cancel queued and future jobs. Return true if running jobs finish within <paramref name="wait"/>.
	/// On Unix, process exit can destroy Slang's globals while worker threads still run.
	/// </summary>
	internal static bool Close( TimeSpan wait )
	{
		List<Action> cancelled;
		var finished = true;
		lock ( queue )
		{
			closed = true;
			cancelled = queue.Select( q => q.Cancel ).ToList();
			queue.Clear();
			Monitor.PulseAll( queue );

			var until = DateTime.UtcNow + wait;
			while ( running > 0 )
			{
				var left = until - DateTime.UtcNow;
				if ( left <= TimeSpan.Zero || !Monitor.Wait( queue, left ) && running > 0 )
				{
					finished = false;
					break;
				}
			}
		}

		foreach ( var cancel in cancelled ) cancel();
		return finished;
	}

	/// <summary>Jobs running now, for tests.</summary>
	internal static int Running
	{
		get
		{
			lock ( queue ) return running;
		}
	}

	/// <summary>Take jobs again after <see cref="Close"/>, for tests.</summary>
	internal static void Reopen()
	{
		lock ( queue )
		{
			closed = false;
			Monitor.PulseAll( queue );
		}
	}

	/// <summary>
	/// On Linux, .NET's BelowNormal priority leaves the nice value unchanged. Lower this worker's CPU share directly.
	/// </summary>
	static void LowerPriorityOnLinux()
	{
		if ( !OperatingSystem.IsLinux() ) return;

		try
		{
			// PRIO_PROCESS with who = 0: the calling thread
			setpriority( 0, 0, 10 );
		}
		catch ( Exception e ) when ( e is DllNotFoundException or EntryPointNotFoundException )
		{
		}
	}

	[System.Runtime.InteropServices.DllImport( "libc", EntryPoint = "setpriority" )]
	static extern int setpriority( int which, int who, int prio );
}
