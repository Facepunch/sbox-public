using Microsoft.Diagnostics.Runtime;
using Sandbox.Crash;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace CrashReporter;

/// <summary>
/// Walks and names native x64 frames with Windows' dbghelp. Names come from PDBs beside the modules, which our own builds
/// have and players don't: without one, a frame is an offset into its module.
/// </summary>
[SupportedOSPlatform( "windows" )]
sealed unsafe partial class NativeStackWalker : IDisposable
{
	const uint ImageFileMachineAmd64 = 0x8664;

	// SYMOPT_UNDNAME | SYMOPT_DEFERRED_LOADS | SYMOPT_LOAD_LINES | SYMOPT_FAIL_CRITICAL_ERRORS | SYMOPT_NO_PROMPTS
	const uint SymbolOptions = 0x2 | 0x4 | 0x10 | 0x200 | 0x80000;

	// An exported name is the nearest one below the address. Further away than this, it's more likely another function
	const ulong MaxExportOffset = 0x100;
	const int SymTypeExport = 4;

	// dbghelp only uses it to tell sessions apart
	static readonly nint Session = 0x5b0c;

	// dbghelp calls back without any state of ours, and is single threaded
	static CrashDump? reading;

	public NativeStackWalker( CrashDump dump )
	{
		reading = dump;
		SymSetOptions( SymbolOptions );

		var folders = dump.Modules.Select( x => Path.GetDirectoryName( x.FileName ) )
			.Where( x => !string.IsNullOrEmpty( x ) && !x.StartsWith( Environment.GetFolderPath( Environment.SpecialFolder.Windows ), StringComparison.OrdinalIgnoreCase ) )
			.Distinct( StringComparer.OrdinalIgnoreCase );

		// A path of our own, or it uses _NT_SYMBOL_PATH, which can mean downloading for minutes
		if ( !SymInitializeW( Session, string.Join( ';', folders ), false ) )
			throw new InvalidOperationException( $"dbghelp didn't start: {Marshal.GetLastPInvokeErrorMessage()}" );

		foreach ( var module in dump.Modules )
			SymLoadModuleExW( Session, 0, module.FileName, null, module.ImageBase, (uint)module.ImageSize, 0, 0 );
	}

	/// <summary>Each frame's instruction pointer, from the innermost out.</summary>
	public List<ulong> Walk( byte[] context )
	{
		var frames = new List<ulong>();
		var dbghelp = NativeLibrary.Load( "dbghelp.dll", typeof( NativeStackWalker ).Assembly, DllImportSearchPath.System32 );
		var moduleBase = NativeLibrary.GetExport( dbghelp, "SymGetModuleBase64" );

		// CONTEXT is aligned to 16 bytes. The frame is a STACKFRAME64: PC, return, frame, stack and backing store
		// addresses first, 16 bytes each with the mode at 12
		var registers = (byte*)NativeMemory.AlignedAlloc( (nuint)context.Length, 16 );
		var frame = stackalloc byte[512];
		try
		{
			context.CopyTo( new Span<byte>( registers, context.Length ) );
			new Span<byte>( frame, 512 ).Clear();
			Address( 0, *(ulong*)(registers + 0xf8) );
			Address( 2, *(ulong*)(registers + 0xa0) );
			Address( 3, *(ulong*)(registers + 0x98) );

			var last = 0ul;
			while ( frames.Count < 1024 && StackWalk64( ImageFileMachineAmd64, Session, 1, frame, registers, &ReadMemory, &FunctionEntry, moduleBase, 0 ) )
			{
				var address = *(ulong*)frame;
				var stack = *(ulong*)(registers + 0x98);

				// The stack only ever shrinks towards the caller, so this is going round in circles
				if ( address == 0 || (frames.Count > 1 && stack <= last) ) break;

				frames.Add( address );
				last = stack;
			}
		}
		finally
		{
			NativeMemory.AlignedFree( registers );
		}

		return frames;

		void Address( int index, ulong value )
		{
			*(ulong*)(frame + index * 16) = value;
			*(int*)(frame + index * 16 + 12) = 3; // AddrModeFlat
		}
	}

	public CrashFrame Describe( ulong address, ModuleInfo module )
	{
		var frame = new CrashFrame { Module = Path.GetFileName( module.FileName ), Method = $"+0x{address - module.ImageBase:x}" };

		// SYMBOL_INFOW, with room for the name after it
		const int nameAt = 84, maxName = 1024;
		var symbol = stackalloc byte[nameAt + maxName * 2 + 8];
		new Span<byte>( symbol, nameAt + maxName * 2 + 8 ).Clear();
		*(uint*)symbol = 88;
		*(uint*)(symbol + 80) = maxName;
		if ( !SymFromAddrW( Session, address, out var offset, symbol ) ) return frame;
		if ( IsExport( module.ImageBase ) && offset > MaxExportOffset ) return frame;

		frame.Method = Marshal.PtrToStringUni( (nint)(symbol + nameAt) ) ?? frame.Method;
		frame.HasSymbol = true;

		// IMAGEHLP_LINEW64
		var line = stackalloc byte[40];
		new Span<byte>( line, 40 ).Clear();
		*(uint*)line = 40;
		if ( SymGetLineFromAddrW64( Session, address, out _, line ) )
			frame.Source = $"{Path.GetFileName( Marshal.PtrToStringUni( *(nint*)(line + 24) ) )}:{*(uint*)(line + 16)}";

		return frame;
	}

	static bool IsExport( ulong moduleBase )
	{
		// IMAGEHLP_MODULEW64, with SymType at 32
		const int size = 3264;
		var info = stackalloc byte[size];
		new Span<byte>( info, size ).Clear();
		*(uint*)info = size;
		return !SymGetModuleInfoW64( Session, moduleBase, info ) || *(int*)(info + 32) == SymTypeExport;
	}

	[UnmanagedCallersOnly]
	static int ReadMemory( nint process, ulong address, byte* buffer, uint size, uint* read )
	{
		var count = 0;
		try { count = reading?.ReadMemory( address, new Span<byte>( buffer, (int)size ) ) ?? 0; }
		catch ( Exception ) { /* Nothing can be thrown through dbghelp. It stops walking */ }
		if ( read is not null ) *read = (uint)count;
		return count > 0 ? 1 : 0;
	}

	/// <summary>dbghelp's own SymFunctionTableAccess64 finds nothing for a process that isn't there.</summary>
	[UnmanagedCallersOnly]
	static void* FunctionEntry( nint process, ulong address )
	{
		try { return reading is null ? null : reading.FunctionEntry( address ); }
		catch ( Exception ) { return null; }
	}

	public void Dispose()
	{
		SymCleanup( Session );
		reading = null;
	}

	[LibraryImport( "dbghelp.dll" )]
	[DefaultDllImportSearchPaths( DllImportSearchPath.System32 )]
	private static partial uint SymSetOptions( uint options );

	[LibraryImport( "dbghelp.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16 )]
	[DefaultDllImportSearchPaths( DllImportSearchPath.System32 )]
	[return: MarshalAs( UnmanagedType.Bool )]
	private static partial bool SymInitializeW( nint process, string searchPath, [MarshalAs( UnmanagedType.Bool )] bool invadeProcess );

	[LibraryImport( "dbghelp.dll", StringMarshalling = StringMarshalling.Utf16 )]
	[DefaultDllImportSearchPaths( DllImportSearchPath.System32 )]
	private static partial ulong SymLoadModuleExW( nint process, nint file, string imageName, string? moduleName, ulong baseOfDll, uint sizeOfDll, nint data, uint flags );

	[LibraryImport( "dbghelp.dll" )]
	[DefaultDllImportSearchPaths( DllImportSearchPath.System32 )]
	[return: MarshalAs( UnmanagedType.Bool )]
	private static partial bool StackWalk64( uint machine, nint process, nint thread, byte* frame, byte* context,
		delegate* unmanaged< nint, ulong, byte*, uint, uint*, int > readMemory, delegate* unmanaged< nint, ulong, void* > functionTableAccess, nint getModuleBase, nint translateAddress );

	[LibraryImport( "dbghelp.dll" )]
	[DefaultDllImportSearchPaths( DllImportSearchPath.System32 )]
	[return: MarshalAs( UnmanagedType.Bool )]
	private static partial bool SymFromAddrW( nint process, ulong address, out ulong displacement, byte* symbol );

	[LibraryImport( "dbghelp.dll" )]
	[DefaultDllImportSearchPaths( DllImportSearchPath.System32 )]
	[return: MarshalAs( UnmanagedType.Bool )]
	private static partial bool SymGetLineFromAddrW64( nint process, ulong address, out uint displacement, byte* line );

	[LibraryImport( "dbghelp.dll" )]
	[DefaultDllImportSearchPaths( DllImportSearchPath.System32 )]
	[return: MarshalAs( UnmanagedType.Bool )]
	private static partial bool SymGetModuleInfoW64( nint process, ulong address, byte* moduleInfo );

	[LibraryImport( "dbghelp.dll" )]
	[DefaultDllImportSearchPaths( DllImportSearchPath.System32 )]
	[return: MarshalAs( UnmanagedType.Bool )]
	private static partial bool SymCleanup( nint process );
}
