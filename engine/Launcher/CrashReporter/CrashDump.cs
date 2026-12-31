using Microsoft.Diagnostics.Runtime;
using Sandbox.Crash;
using System.Reflection.PortableExecutable;

namespace CrashReporter;

/// <summary>
/// The crashed thread of a minidump, as the crash window shows it: what the exception was, and the stack from where it was
/// raised. The minidump must be from this computer, since the modules' own files are read.
/// </summary>
sealed class CrashDump : IDisposable
{
	/// <summary>More than this is a stack overflow, repeating itself.</summary>
	public const int MaxFrames = 200;

	readonly DataTarget target;
	readonly List<ModuleInfo> modules;
	readonly Dictionary<ulong, PEReader?> images = new();

	public MinidumpException Exception { get; }

	CrashDump( DataTarget target, MinidumpException exception )
	{
		this.target = target;
		Exception = exception;
		modules = target.EnumerateModules().OrderBy( x => x.ImageBase ).ToList();
	}

	/// <summary>Null when it isn't a minidump, or not one of a crash.</summary>
	public static CrashDump? Open( Stream minidump )
	{
		if ( MinidumpException.Read( minidump ) is not { } exception )
		{
			minidump.Dispose();
			return null;
		}

		minidump.Position = 0;
		return new CrashDump( DataTarget.LoadDump( "crash", minidump ), exception );
	}

	/// <summary>The crashed thread's native frames, innermost first, down to the first managed one.</summary>
	public List<CrashFrame> ReadStack()
	{
		var frames = new List<CrashFrame>();

		if ( OperatingSystem.IsWindows() )
		{
			using var walker = new NativeStackWalker( this );
			foreach ( var address in walker.Walk( Exception.Context ) )
			{
				// Compiled C# is in no module, or in its assembly when it was compiled ahead of time
				if ( ModuleAt( address ) is not { } module || module.IsManaged ) break;

				// A return address is the instruction after the call, which can be the next line, or the next function
				frames.Add( walker.Describe( frames.Count == 0 ? address : address - 1, module ) );
				if ( frames.Count >= MaxFrames ) break;
			}
		}

		if ( frames.Count == 0 ) frames.Add( Unknown( Exception.InstructionPointer ) );
		return frames;
	}

	CrashFrame Unknown( ulong address ) => ModuleAt( address ) is { } module
		? new CrashFrame { Module = Path.GetFileName( module.FileName ), Method = $"+0x{address - module.ImageBase:x}" }
		: new CrashFrame { Module = "unknown", Method = $"0x{address:x16}" };

	internal IReadOnlyList<ModuleInfo> Modules => modules;

	internal ModuleInfo? ModuleAt( ulong address )
	{
		foreach ( var module in modules )
		{
			if ( address >= module.ImageBase && address < module.ImageBase + (ulong)module.ImageSize ) return module;
		}
		return null;
	}

	/// <summary>
	/// Read the crashed process's memory. A minidump holds the stacks and little else, so code and unwind data come from the
	/// modules' files.
	/// </summary>
	internal int ReadMemory( ulong address, Span<byte> buffer )
	{
		var read = target.DataReader.Read( address, buffer );
		if ( read > 0 || ModuleAt( address ) is not { } module ) return read;

		if ( ImageOf( module ) is not { } image ) return 0;

		var data = image.GetSectionData( (int)(address - module.ImageBase) );
		var length = Math.Min( buffer.Length, data.Length );
		if ( length > 0 ) data.GetContent( 0, length ).CopyTo( buffer );
		return length;
	}

	/// <summary>
	/// The x64 RUNTIME_FUNCTION of the function at an address, which says how to unwind it. Null for one that has none,
	/// which only needs its return address popped.
	/// </summary>
	internal unsafe void* FunctionEntry( ulong address )
	{
		if ( ModuleAt( address ) is not { } module || ImageOf( module ) is not { } image ) return null;
		if ( image.PEHeaders.PEHeader?.ExceptionTableDirectory is not { Size: > 0 } table ) return null;

		// The file can have less of it than it says it does
		var data = image.GetSectionData( table.RelativeVirtualAddress );
		var entries = new ReadOnlySpan<uint>( data.Pointer, Math.Min( table.Size, data.Length ) / sizeof( uint ) );
		return EntryAt( entries, (uint)(address - module.ImageBase) ) is >= 0 and var index ? (uint*)data.Pointer + index * EntrySize : null;
	}

	/// <summary>Begin, end and unwind data, each an offset into the module, in order of where they begin.</summary>
	const int EntrySize = 3;

	/// <summary>Which entry of an exception table an offset into its module is in, or -1.</summary>
	internal static int EntryAt( ReadOnlySpan<uint> entries, uint offset )
	{
		var (low, high) = (0, entries.Length / EntrySize - 1);
		while ( low <= high )
		{
			var middle = (low + high) / 2;
			if ( offset < entries[middle * EntrySize] ) high = middle - 1;
			else if ( offset >= entries[middle * EntrySize + 1] ) low = middle + 1;
			else return middle;
		}
		return -1;
	}

	PEReader? ImageOf( ModuleInfo module )
	{
		if ( images.TryGetValue( module.ImageBase, out var image ) ) return image;

		try { image = File.Exists( module.FileName ) ? new PEReader( File.OpenRead( module.FileName ) ) : null; }
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException or BadImageFormatException ) { image = null; }
		return images[module.ImageBase] = image;
	}

	public void Dispose()
	{
		foreach ( var image in images.Values ) image?.Dispose();
		target.Dispose();
	}
}

/// <summary>A minidump's exception stream, which ClrMD doesn't expose.</summary>
sealed record MinidumpException( uint ThreadId, uint Code, ulong Address, ulong[] Parameters, byte[] Context )
{
	const uint Signature = 0x504d444d; // MDMP
	const uint ThreadListStream = 3;
	const uint ExceptionStream = 6;

	// CONTEXT for x64
	const int ContextSize = 1232;
	public ulong StackPointer => BitConverter.ToUInt64( Context, 0x98 );
	public ulong InstructionPointer => BitConverter.ToUInt64( Context, 0xf8 );

	/// <summary>Whether both are of the same crash. Two programs can crash within a moment of each other.</summary>
	public bool IsSameAs( MinidumpException other ) =>
		ThreadId == other.ThreadId && Code == other.Code && Address == other.Address && StackPointer == other.StackPointer;

	/// <summary>
	/// The thread that sent a report is down as the one that crashed, which it isn't when the engine's watchdog sent it. This
	/// names the one whose stack the crash is on.
	/// </summary>
	public static void CorrectThread( byte[] dump )
	{
		var stream = new MemoryStream( dump );
		if ( Read( stream ) is not { } exception || ThreadWithStackAt( stream, exception.StackPointer ) is not { } thread || thread == exception.ThreadId ) return;

		Console.WriteLine( $"Thread {exception.ThreadId} sent the report for {thread}" );
		using var reader = new BinaryReader( stream );
		if ( Find( reader, ExceptionStream ) is { } at ) BitConverter.TryWriteBytes( dump.AsSpan( (int)at ), thread );
	}

	static uint? ThreadWithStackAt( Stream dump, ulong address )
	{
		try
		{
			using var reader = new BinaryReader( dump, System.Text.Encoding.UTF8, leaveOpen: true );
			if ( Find( reader, ThreadListStream ) is not { } at ) return null;

			// MINIDUMP_THREAD_LIST: a count, then 48 bytes each with the stack's address and size at 24
			dump.Position = at;
			var count = reader.ReadUInt32();
			for ( var i = 0u; i < count; i++ )
			{
				dump.Position = at + 4 + i * 48L;
				var thread = reader.ReadUInt32();
				dump.Position += 20;
				var start = reader.ReadUInt64();
				if ( address >= start && address - start < reader.ReadUInt32() ) return thread;
			}
		}
		catch ( Exception e ) when ( IsMalformed( e ) ) { }

		return null;
	}

	/// <summary>Where one of a minidump's streams is.</summary>
	static long? Find( BinaryReader reader, uint type )
	{
		var dump = reader.BaseStream;
		dump.Position = 0;
		if ( reader.ReadUInt32() != Signature ) return null;

		dump.Position = 8;
		var streams = reader.ReadUInt32();
		var directory = reader.ReadUInt32();
		for ( var i = 0u; i < streams; i++ )
		{
			dump.Position = directory + i * 12L;
			if ( reader.ReadUInt32() != type ) continue;

			dump.Position += 4;
			return reader.ReadUInt32();
		}
		return null;
	}

	/// <summary>Cut short, or pointing somewhere that isn't in it.</summary>
	static bool IsMalformed( Exception e ) => e is IOException or ArgumentException;

	/// <summary>Null when it isn't a minidump, or not one of a crash.</summary>
	public static MinidumpException? Read( Stream dump )
	{
		try
		{
			using var reader = new BinaryReader( dump, System.Text.Encoding.UTF8, leaveOpen: true );
			if ( Find( reader, ExceptionStream ) is not { } at ) return null;

			// MINIDUMP_EXCEPTION_STREAM: the thread, the exception record, then where the context is
			dump.Position = at;
			var thread = reader.ReadUInt32();
			dump.Position += 4;
			var code = reader.ReadUInt32();
			dump.Position += 12;
			var address = reader.ReadUInt64();
			var count = Math.Min( reader.ReadUInt32(), 15 );
			dump.Position += 4;
			var parameters = new ulong[15];
			for ( var p = 0; p < parameters.Length; p++ ) parameters[p] = reader.ReadUInt64();

			if ( reader.ReadUInt32() < ContextSize ) return null;
			dump.Position = reader.ReadUInt32();
			var context = reader.ReadBytes( ContextSize );
			return context.Length == ContextSize ? new MinidumpException( thread, code, address, parameters[..(int)count], context ) : null;
		}
		catch ( Exception e ) when ( IsMalformed( e ) )
		{
			return null;
		}
	}

	/// <summary>In words, "Access violation reading 0x0000000000000000".</summary>
	public string Describe() => Code switch
	{
		0xC0000005 when Parameters.Length >= 2 => $"Access violation {Parameters[0] switch { 0 => "reading", 1 => "writing", _ => "executing" }} 0x{Parameters[1]:x16}",
		0xC0000005 => "Access violation",
		0xC0000006 => "A file in use couldn't be read from disk",
		0xC0000017 => "Out of memory",
		0xC000001D => "Illegal instruction",
		0xC0000094 => "Integer division by zero",
		0xC00000FD => "Stack overflow",
		0xC0000374 => "The heap is corrupted",
		0xC0000409 => "The program stopped itself after an unrecoverable error",
		0xC0000420 => "Assertion failed",
		0xE0434352 => "Unhandled .NET exception",
		0xE06D7363 => "Unhandled C++ exception",
		_ => $"Exception 0x{Code:x8}"
	};
}
