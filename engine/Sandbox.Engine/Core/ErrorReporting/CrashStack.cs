using Sandbox.Crash;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sandbox.Engine;

/// <summary>
/// The C# half of a native crash's stack. The native crash handler calls this on the crashed thread, from inside the call
/// that crashed, to write it beside the minidump for CrashReporter.
/// </summary>
[SkipHotload]
internal static unsafe class CrashStack
{
	public static void Install()
	{
		delegate* unmanaged< char*, void > writer = &Write;
		NativeErrorReporter.SetManagedStackWriter( (IntPtr)writer );

		// So that a crash has as little as possible left to compile
		RuntimeHelpers.PrepareMethod( typeof( CrashStack ).GetMethod( nameof( WriteTo ), System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic ).MethodHandle );
	}

	[UnmanagedCallersOnly]
	static void Write( char* path )
	{
		// Without this method and WriteTo, which are only here because of the crash
		try { WriteTo( new string( path ), new StackTrace( 1, true ) ); }
		catch ( Exception ) { /* The report goes without it */ }
	}

	internal static void WriteTo( string path, StackTrace stack ) =>
		File.WriteAllText( path, new CrashDetails { Frames = CrashDialog.Frames( stack ) }.ToLine() );
}
