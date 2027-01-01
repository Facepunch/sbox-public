using System.Runtime.CompilerServices;
using System.Threading;

namespace Sandbox.Diagnostics;

/// <summary>
/// A named region for profiler captures. Use <see cref="Open"/> for one-off work.
/// For repeated work, keep a static readonly scope and call <see cref="Start()"/> to reuse its registration.
/// </summary>
public sealed class ProfileScope
{
	readonly string _name, _file;
	readonly int _line;
	int _id, _registeredGeneration;

	// Scopes and worker threads can outlive the native registry they registered with.
	static int _generation = 1;
	[ThreadStatic] static int t_attachedGeneration;

	internal static void ResetRegistrations() => Interlocked.Increment( ref _generation );

	/// <summary>
	/// Define a reusable scope for a fixed operation at the caller's source location.
	/// </summary>
	public ProfileScope( string name, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0 )
	{
		ArgumentException.ThrowIfNullOrEmpty( name );
		// Bounded so names can't bloat the process-wide scope registry or saved captures
		_name = name.Truncate( 256 );
		_file = file?.Length > 1024 ? file[^1024..] : file;
		_line = line;
	}

	/// <summary>
	/// Time a one-off operation on this thread. The scope is allocated only while profiling.
	/// Dispose the returned instance before awaiting or switching threads.
	/// </summary>
	public static Instance Open( string name, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0 )
	{
		if ( !ProfileServices.ScopesActive ) return default;
		return new ProfileScope( name, file, line ).Start();
	}

	/// <summary>
	/// Begin a scope on this thread. Never carry it across an await or to another thread.
	/// </summary>
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	public Instance Start() => Start( null );

	/// <summary>
	/// Begin a scope with a short label for this instance, like the object it works on. Labels are interned, so keep their variety small.
	/// </summary>
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	internal Instance Start( string label ) => ProfileServices.ScopesActive ? new( Begin( label ) ) : default;

	/// <summary>
	/// Begin a scope on this thread for a caller that can't hold an <see cref="Instance"/>, like a zone opened and closed by
	/// separate calls: a token for <see cref="End"/>, 0 while nothing profiles.
	/// </summary>
	internal ulong BeginToken() => ProfileServices.ScopesActive ? Begin( null ) : 0;

	/// <summary>End a scope <see cref="BeginToken"/> began, on the thread that began it.</summary>
	internal static void End( ulong token )
	{
		if ( token != 0 ) ProfileServices.End( token );
	}

	ulong Begin( string label )
	{
		var generation = Volatile.Read( ref _generation );
		var id = Volatile.Read( ref _registeredGeneration ) == generation ? _id : Register( generation );
		if ( id < 0 ) return 0;
		if ( t_attachedGeneration != generation && ProfileServices.IsRecording() && !Attach( generation ) ) return 0;
		return ProfileServices.Begin( (uint)id, ProfileServices.Label( label ) );
	}

	// Begin runs without a GC transition, so a recording thread's ring is claimed and allocated here first
	[MethodImpl( MethodImplOptions.NoInlining )]
	static bool Attach( int generation )
	{
		if ( !ProfileServices.AttachThread() ) return false;
		t_attachedGeneration = generation;
		return true;
	}

	[MethodImpl( MethodImplOptions.NoInlining )]
	int Register( int generation )
	{
		// Native registration deduplicates racing threads and hotloaded copies
		var id = (int)ProfileServices.RegisterScope( _name, _file, _line );
		if ( id == 0 ) id = -1; // Registry full, don't retry every time
		_id = id;
		Volatile.Write( ref _registeredGeneration, generation );
		return id;
	}

	/// <summary>An open scope, disposed once on the thread that started it.</summary>
	public ref struct Instance
	{
		ulong _token;
		internal Instance( ulong token ) { _token = token; }
		[MethodImpl( MethodImplOptions.AggressiveInlining )]
		public void Dispose()
		{
			if ( _token == 0 ) return;
			ProfileServices.End( _token );
			_token = 0;
		}
	}
}
