using System.Runtime.InteropServices;

namespace Sandbox;

/// <summary>
/// A thread's floating-point mode: how it treats denormals and how it rounds. The engine's native threads and the main
/// thread flush denormals to zero, threads the runtime starts don't, and the same sum can come out a bit different in each.
/// <see cref="JobDispatcher"/> runs a job in its caller's mode, so a result doesn't depend on which thread worked it out.
/// Values are <c>_controlfp</c>'s on every platform: on Linux they're read from and written to the SSE control register
/// through the C library's floating-point environment (<c>_DN_FLUSH</c> is flush-to-zero with denormals-are-zero).
/// </summary>
[SkipHotload]
internal static unsafe class FloatingPointMode
{
	/// <summary>
	/// Denormal inputs and results are flushed to zero (<c>_DN_FLUSH</c>).
	/// </summary>
	internal const uint FlushDenormals = 0x01000000;

	// _MCW_DN | _MCW_RC: denormal handling and rounding. Exception masks stay as each thread has them.
	const uint Mask = 0x03000000 | 0x00000300;

	static readonly bool IsX86 = RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.X86;

	static readonly bool Linux = OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture is Architecture.X64;

	static readonly bool Supported = OperatingSystem.IsWindows() && IsX86 || Linux;

	/// <summary>
	/// This thread's mode, or 0 where it isn't read (outside Windows on x86 and x64 and Linux on x64).
	/// </summary>
	internal static uint Current => Supported ? Read() & Mask : 0;

	/// <summary>
	/// Put this thread in <paramref name="mode"/>, a value of <see cref="Current"/>.
	/// </summary>
	internal static void Set( uint mode )
	{
		if ( !Supported ) return;
		if ( (Read() & Mask) == mode ) return;

		Write( mode, Mask );
	}

	// _controlfp is called through a pointer bound on first use, not a P/Invoke: a P/Invoke without a GC transition is bound
	// when its caller is compiled, so precompiling the callers (PreJIT, on every start) failed on Linux, where there's no
	// ucrtbase.dll, even though nothing calls them there.
	static delegate* unmanaged[Cdecl, SuppressGCTransition]< uint, uint, uint > controlFp;

	static uint Read() => Linux ? LinuxRead() : ControlFp( 0, 0 );

	static void Write( uint value, uint mask )
	{
		if ( Linux ) LinuxWrite( value, mask );
		else ControlFp( value, mask );
	}

	static uint ControlFp( uint value, uint mask )
	{
		var fn = controlFp;
		if ( fn == null )
		{
			var library = NativeLibrary.Load( "ucrtbase.dll", typeof( FloatingPointMode ).Assembly, null );
			controlFp = fn = (delegate* unmanaged[Cdecl, SuppressGCTransition]< uint, uint, uint >)NativeLibrary.GetExport( library, "_controlfp" );
		}

		return fn( value, mask );
	}

	// Linux x64: glibc's fenv_t is the x87 environment (28 bytes) then MXCSR. fegetenv and fesetenv are bound on first use,
	// as _controlfp is.
	const int FenvSize = 32;
	const int MxcsrOffset = 28;
	const uint MxcsrDaz = 0x0040;
	const uint MxcsrFtz = 0x8000;
	const int MxcsrRoundingShift = 13;

	static delegate* unmanaged[Cdecl, SuppressGCTransition]< byte*, int > feGetEnv;
	static delegate* unmanaged[Cdecl, SuppressGCTransition]< byte*, int > feSetEnv;

	// Set when the math library's environment calls can't be found: the mode then reads as 0 and setting it does nothing
	static bool linuxUnbound;

	static bool BindLinux()
	{
		if ( feGetEnv != null ) return true;
		if ( linuxUnbound ) return false;

		// fegetenv and fesetenv are the math library's
		if ( !NativeLibrary.TryLoad( "libm.so.6", out var library )
			|| !NativeLibrary.TryGetExport( library, "fesetenv", out var set )
			|| !NativeLibrary.TryGetExport( library, "fegetenv", out var get ) )
		{
			linuxUnbound = true;
			return false;
		}

		feSetEnv = (delegate* unmanaged[Cdecl, SuppressGCTransition]< byte*, int >)set;
		feGetEnv = (delegate* unmanaged[Cdecl, SuppressGCTransition]< byte*, int >)get;
		return true;
	}

	static uint LinuxRead()
	{
		if ( !BindLinux() ) return 0;
		var env = stackalloc byte[FenvSize];
		feGetEnv( env );
		return FromMxcsr( *(uint*)(env + MxcsrOffset) );
	}

	static void LinuxWrite( uint value, uint mask )
	{
		if ( !BindLinux() ) return;
		var env = stackalloc byte[FenvSize];
		feGetEnv( env );
		var mxcsr = (uint*)(env + MxcsrOffset);
		*mxcsr = ToMxcsr( *mxcsr, value, mask );
		feSetEnv( env );
	}

	/// <summary>The <c>_controlfp</c> denormal (<c>_MCW_DN</c>) and rounding (<c>_MCW_RC</c>) bits an SSE control register holds.</summary>
	internal static uint FromMxcsr( uint mxcsr )
	{
		var daz = (mxcsr & MxcsrDaz) != 0;
		var ftz = (mxcsr & MxcsrFtz) != 0;
		// _DN_FLUSH, _DN_FLUSH_OPERANDS_SAVE_RESULTS, _DN_SAVE_OPERANDS_FLUSH_RESULTS, _DN_SAVE
		uint denormals = daz && ftz ? 0x01000000u : daz ? 0x02000000u : ftz ? 0x03000000u : 0;
		return denormals | (((mxcsr >> MxcsrRoundingShift) & 3) << 8);
	}

	/// <summary><paramref name="mxcsr"/> with the <c>_controlfp</c> bits of <paramref name="value"/> under <paramref name="mask"/> put in.</summary>
	internal static uint ToMxcsr( uint mxcsr, uint value, uint mask )
	{
		if ( (mask & 0x03000000) != 0 )
		{
			var (daz, ftz) = (value & 0x03000000) switch
			{
				0x01000000 => (true, true),
				0x02000000 => (true, false),
				0x03000000 => (false, true),
				_ => (false, false),
			};
			mxcsr = (mxcsr & ~(MxcsrDaz | MxcsrFtz)) | (daz ? MxcsrDaz : 0) | (ftz ? MxcsrFtz : 0);
		}

		if ( (mask & 0x00000300) != 0 ) mxcsr = (mxcsr & ~(3u << MxcsrRoundingShift)) | (((value >> 8) & 3) << MxcsrRoundingShift);
		return mxcsr;
	}
}
