using System.Runtime.CompilerServices;
using System.Threading;

namespace Sandbox.Diagnostics;

/// <summary>
/// A named region for profiler captures. Declare one as a static readonly field and time work with <c>using var scope = Scope.Start();</c>.
/// Name a fixed operation, not an object. Costs a flag check while nothing profiles.
/// </summary>
public sealed class ProfileScope
{
	readonly string _name, _file;
	readonly int _line;
	int _id;

	public ProfileScope( string name, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0 )
	{
		ArgumentException.ThrowIfNullOrEmpty( name );
		// Bounded so names can't bloat the process-wide scope registry or saved captures
		_name = name.Length > 256 ? name[..256] : name;
		_file = file?.Length > 1024 ? file[^1024..] : file;
		_line = line;
	}

	/// <summary>Begin a scope on this thread. Never carry it across an await or to another thread.</summary>
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	public Instance Start()
	{
		if ( !Profiler.ScopesActive ) return Sandbox.Utility.ProfilerZones.Tracy ? new( 0, TracyBegin() ) : default;
		return new( Begin( null ), Sandbox.Utility.ProfilerZones.Tracy && TracyBegin() );
	}

	/// <summary>Begin a scope with a short label for this instance, like the object it works on. Labels are interned, so keep their variety small.</summary>
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	internal Instance Start( string label )
	{
		if ( !Profiler.ScopesActive ) return Sandbox.Utility.ProfilerZones.Tracy ? new( 0, TracyBegin() ) : default;
		return new( Begin( label ), Sandbox.Utility.ProfilerZones.Tracy && TracyBegin() );
	}

	// The scope's name as UTF-8 for the -tracy client, made once: Tracy keeps the pointer
	System.IntPtr _tracyName;
	const string TimingsPrefix = "Timings.";

	/// <summary>
	/// With <c>-tracy</c> (<see cref="Sandbox.Utility.ProfilerZones.Tracy"/>), the scope as a zone of that client too: the
	/// engine's native profiler has no Tracy of its own on every platform, so without this its scopes (the frame's phases,
	/// <see cref="PerformanceStats.Timings"/>) wouldn't show beside Borealis's zones.
	/// </summary>
	bool TracyBegin()
	{
		var name = Volatile.Read( ref _tracyName );
		if ( name == System.IntPtr.Zero )
		{
			// A timing's zone under its own name ("RunFrame", not "Timings.RunFrame"), as Tracy has always shown it
			var made = System.Runtime.InteropServices.Marshal.StringToCoTaskMemUTF8( _name.StartsWith( TimingsPrefix, StringComparison.Ordinal ) ? _name[TimingsPrefix.Length..] : _name );
			name = Interlocked.CompareExchange( ref _tracyName, made, System.IntPtr.Zero );
			if ( name == System.IntPtr.Zero ) name = made;
			else System.Runtime.InteropServices.Marshal.FreeCoTaskMem( made );
		}

		Sandbox.Utility.ProfilerZones.Begin( name, 0xA0A0A0FF );
		return true;
	}

	/// <summary>
	/// Begin a scope on this thread for a caller that can't hold an <see cref="Instance"/>, like a zone opened and closed by
	/// separate calls: a token for <see cref="End"/>, 0 while nothing profiles.
	/// </summary>
	internal ulong BeginToken() => Profiler.ScopesActive ? Begin( null ) : 0;

	/// <summary>End a scope <see cref="BeginToken"/> began, on the thread that began it.</summary>
	internal static void End( ulong token )
	{
		if ( token != 0 ) NativeEngine.Profiler.End( token );
	}

	ulong Begin( string label )
	{
		var id = Volatile.Read( ref _id );
		if ( id == 0 ) id = Register();
		if ( id < 0 ) return 0;
		if ( !t_attached && Profiler.IsRecording && !Attach() ) return 0;
		return NativeEngine.Profiler.Begin( (uint)id, Profiler.Label( label ) );
	}

	[ThreadStatic] static bool t_attached;

	// Begin runs without a GC transition, so a recording thread's ring is claimed and allocated here first
	[MethodImpl( MethodImplOptions.NoInlining )]
	static bool Attach() => t_attached = NativeEngine.Profiler.AttachThread();

	[MethodImpl( MethodImplOptions.NoInlining )]
	int Register()
	{
		// Native registration deduplicates racing threads and hotloaded copies
		var id = (int)NativeEngine.Profiler.RegisterScope( _name, _file, _line );
		if ( id == 0 ) id = -1; // Registry full, don't retry every time
		Volatile.Write( ref _id, id );
		return id;
	}

	/// <summary>An open scope, disposed once on the thread that started it.</summary>
	public ref struct Instance
	{
		ulong _token;
		bool _tracy;
		internal Instance( ulong token, bool tracy = false ) { _token = token; _tracy = tracy; }
		[MethodImpl( MethodImplOptions.AggressiveInlining )]
		public void Dispose()
		{
			if ( _tracy )
			{
				_tracy = false;
				Sandbox.Utility.ProfilerZones.End();
			}

			if ( _token == 0 ) return;
			NativeEngine.Profiler.End( _token );
			_token = 0;
		}
	}
}
