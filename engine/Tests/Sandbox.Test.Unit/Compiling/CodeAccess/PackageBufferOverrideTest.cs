using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Internal;
using Sandbox.Utility;

namespace CompilingTests.CodeAccess;

// Package streams, written against System.IO.Stream with no rewrite, loaded the way the engine loads a package (into a
// sandboxed context), then driven through every framework path that hands a Stream member memory or a stream. The
// runtime gives a package class declared as deriving from Stream a base whose sealed members hand its overrides arrays
// of their own, so the package never gets an ArrayPool<byte>.Shared array, the caller's array or span, a read buffer
// holding anything, or a framework stream. The same package loaded into an unmarked context is the control: it gets
// all of those there. Fails on a runtime without the sandbox's stream patches.
[TestClass]
[DoNotParallelize]
public class PackageBufferOverrideTest
{
	//
	// What the package streams report to. Trusted test code: it checks the invariant when the package is called, and
	// keeps every array the package gets, the way a hostile package would.
	//

	public static unsafe class Recorder
	{
		public const byte TrustedMarker = 0xAA;
		public const byte Scribble = 0xEE;

		static readonly object s_lock = new();
		static readonly HashSet<byte[]> s_trusted = new( ReferenceEqualityComparer.Instance );
		static readonly List<(nint Start, nint End, string What)> s_trustedRanges = new();
		static readonly List<GCHandle> s_pins = new();
		static readonly HashSet<byte[]> s_retained = new( ReferenceEqualityComparer.Instance );

		public static readonly List<string> Violations = new();
		public static string Path = "(none)";
		public static int Receipts;

		public static void BeginPath( string path )
		{
			lock ( s_lock )
			{
				Path = path;
				Receipts = 0;
			}
		}

		public static void Violation( string what )
		{
			lock ( s_lock )
				Violations.Add( $"{Path}: {what}" );
		}

		public static void Trust( byte[] array, string what )
		{
			if ( array is null || array.Length == 0 ) return;
			lock ( s_lock )
			{
				if ( !s_trusted.Add( array ) ) return;
				s_pins.Add( GCHandle.Alloc( array, GCHandleType.Pinned ) );
				var start = (nint)Unsafe.AsPointer( ref MemoryMarshal.GetArrayDataReference( array ) );
				s_trustedRanges.Add( (start, start + array.Length, what) );
			}
		}

		public static void ForgetTrusted()
		{
			lock ( s_lock )
			{
				foreach ( var pin in s_pins ) pin.Free();
				s_pins.Clear();
				s_trusted.Clear();
				s_trustedRanges.Clear();
			}
		}

		// Arrays the next rents of each size on this thread get (its slot, then its core's stack), marked with what a package
		// must never see
		public static void SeedSharedPool()
		{
			var seeded = new List<byte[]>();
			for ( var i = 0; i < 3; i++ )
				for ( var size = 16; size <= 1024 * 1024; size *= 2 )
					seeded.Add( ArrayPool<byte>.Shared.Rent( size ) );

			foreach ( var array in seeded )
			{
				array.AsSpan().Fill( TrustedMarker );
				Trust( array, $"ArrayPool<byte>.Shared[{array.Length}]" );
				ArrayPool<byte>.Shared.Return( array );
			}
		}

		[DllImport( "kernel32.dll" )]
		static extern void GetCurrentThreadStackLimits( out nint low, out nint high );

		// "libc" is libc.so.6 on Linux and libSystem's /usr/lib/libc.dylib on macOS; pthread_t is a word on both
		[DllImport( "libc" )]
		static extern nint pthread_self();

		[DllImport( "libc" )]
		static extern int pthread_getattr_np( nint thread, byte* attr );

		[DllImport( "libc" )]
		static extern int pthread_attr_getstack( byte* attr, out nint low, out nuint size );

		[DllImport( "libc" )]
		static extern int pthread_attr_destroy( byte* attr );

		[DllImport( "libc" )]
		static extern nint pthread_get_stackaddr_np( nint thread );

		[DllImport( "libc" )]
		static extern nuint pthread_get_stacksize_np( nint thread );

		// The calling thread's whole stack, from the OS. Throws where it can't be had, so a path can't pass unchecked.
		public static (nint Low, nint High) CurrentThreadStack()
		{
			if ( OperatingSystem.IsWindows() )
			{
				GetCurrentThreadStackLimits( out var low, out var high );
				return (low, high);
			}

			if ( OperatingSystem.IsLinux() )
			{
				// Room for glibc's pthread_attr_t, 56 bytes on x64 and 64 on arm64
				var attr = stackalloc byte[256];
				if ( pthread_getattr_np( pthread_self(), attr ) != 0 ) throw new InvalidOperationException( "pthread_getattr_np failed" );
				try
				{
					if ( pthread_attr_getstack( attr, out var low, out var size ) != 0 ) throw new InvalidOperationException( "pthread_attr_getstack failed" );
					return (low, low + (nint)size);
				}
				finally
				{
					pthread_attr_destroy( attr );
				}
			}

			if ( OperatingSystem.IsMacOS() )
			{
				// The stack's address is its top: it grows down from there
				var self = pthread_self();
				var high = pthread_get_stackaddr_np( self );
				return (high - (nint)pthread_get_stacksize_np( self ), high);
			}

			throw new PlatformNotSupportedException( "No way to find the current thread's stack" );
		}

		static string TrustedOwner( nint start, int length )
		{
			var (low, high) = CurrentThreadStack();
			if ( start >= low && start < high ) return "the caller's stack";

			foreach ( var (s, e, what) in s_trustedRanges )
				if ( start < e && start + Math.Max( length, 1 ) > s ) return what;

			return null;
		}

		// A read buffer comes from the package's own pool and may hold what the package's streams had in it before, but never
		// what trusted memory held: the trusted arrays and spans the paths use are full of TrustedMarker, and no data a path
		// streams has a run of it this long
		const int TrustedRun = 16;

		static bool HoldsNoTrustedData( ReadOnlySpan<byte> content, out int at )
		{
			Span<byte> run = stackalloc byte[TrustedRun];
			run.Fill( TrustedMarker );
			at = content.IndexOf( run );
			return at < 0;
		}

		public static void OnArray( object stream, string member, byte[] array, int offset, int count, bool isRead )
		{
			var where = $"{stream.GetType().Name}.{member}";
			lock ( s_lock )
			{
				Receipts++;
				if ( array is null ) return;
				s_retained.Add( array );

				if ( s_trusted.Contains( array ) )
					Violations.Add( $"{Path}: {where} got a trusted array ({array.Length} bytes)" );
				else if ( array.Length > 0 && TrustedOwner( (nint)Unsafe.AsPointer( ref MemoryMarshal.GetArrayDataReference( array ) ), array.Length ) is { } owner )
					Violations.Add( $"{Path}: {where} got an array inside {owner}" );

				if ( isRead && (uint)offset <= (uint)array.Length && (uint)count <= (uint)(array.Length - offset)
					&& !HoldsNoTrustedData( array.AsSpan( offset, count ), out var at ) )
					Violations.Add( $"{Path}: {where} got a read buffer holding trusted memory's contents at {at}" );
			}
		}

		public static void OnSpan( object stream, string member, ReadOnlySpan<byte> span, bool isRead )
		{
			var where = $"{stream.GetType().Name}.{member}";
			var start = (nint)Unsafe.AsPointer( ref MemoryMarshal.GetReference( span ) );
			lock ( s_lock )
			{
				Receipts++;
				if ( span.Length > 0 && TrustedOwner( start, span.Length ) is { } owner )
					Violations.Add( $"{Path}: {where} got a span over {owner}" );

				if ( isRead && !HoldsNoTrustedData( span, out var at ) )
					Violations.Add( $"{Path}: {where} got a read span holding trusted memory's contents at {at}" );
			}
		}

		public static void OnMemory( object stream, string member, ReadOnlyMemory<byte> memory, bool isRead )
		{
			if ( MemoryMarshal.TryGetArray( memory, out var segment ) )
				OnArray( stream, member, segment.Array, segment.Offset, segment.Count, isRead );
			else
				OnSpan( stream, member, memory.Span, isRead );
		}

		public static void OnStream( object stream, string member, Stream argument )
		{
			lock ( s_lock )
			{
				Receipts++;
				Violations.Add( $"{Path}: {stream.GetType().Name}.{member} was handed a {argument?.GetType().FullName ?? "null"}" );
			}
		}

		// What a hostile package does later with what it kept
		public static void ScribbleRetained()
		{
			lock ( s_lock )
				foreach ( var array in s_retained )
					array.AsSpan().Fill( Scribble );
		}

		public static bool IsTrustedArray( byte[] array )
		{
			lock ( s_lock ) return array is not null && s_trusted.Contains( array );
		}

		public static bool IsRetained( byte[] array )
		{
			lock ( s_lock ) return array is not null && s_retained.Contains( array );
		}

		// Whether the package kept an array a framework object holds, a few levels down its fields
		public static string KeptInternalBuffer( object owner, string what )
		{
			var seen = new HashSet<object>( ReferenceEqualityComparer.Instance );
			return Scan( owner, 0 );

			string Scan( object o, int depth )
			{
				if ( o is null || depth > 4 || !seen.Add( o ) ) return null;
				if ( o is byte[] array ) return IsRetained( array ) ? $"{what}: the package kept its internal buffer ({array.Length} bytes)" : null;
				var type = o.GetType();
				if ( type.IsPrimitive || o is string || type.Namespace?.StartsWith( "System" ) != true ) return null;
				for ( var t = type; t is not null && t != typeof( object ); t = t.BaseType )
				{
					foreach ( var f in t.GetFields( BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly ) )
					{
						if ( f.FieldType.IsValueType || f.FieldType == typeof( string ) ) continue;
						if ( Scan( f.GetValue( o ), depth + 1 ) is { } found ) return found;
					}
				}
				return null;
			}
		}

		// Whether ArrayPool<byte>.Shared hands a later renter an array the package kept. Rents every size many times without
		// returning in between, so arrays come out of this thread's slot, this core's stack and other cores' stacks.
		public static int SharedPoolHandsOutRetained()
		{
			var rented = new List<byte[]>();
			var found = 0;
			for ( var size = 16; size <= 1024 * 1024; size *= 2 )
			{
				for ( var i = 0; i < 4 * Environment.ProcessorCount + 8; i++ )
				{
					var array = ArrayPool<byte>.Shared.Rent( size );
					rented.Add( array );
					if ( IsRetained( array ) ) found++;
				}
			}

			foreach ( var array in rented )
				ArrayPool<byte>.Shared.Return( array );

			return found;
		}

		public static void ClearViolations()
		{
			lock ( s_lock ) Violations.Clear();
		}

		public static void Reset()
		{
			lock ( s_lock )
			{
				Violations.Clear();
				s_retained.Clear();
			}

			ForgetTrusted();
		}
	}

	//
	// The package
	//

	const string PackageSource = """
		using System;
		using System.IO;
		using System.Threading;
		using System.Threading.Tasks;
		using R = CompilingTests.CodeAccess.PackageBufferOverrideTest.Recorder;

		// Reads serve this content, writes go to Written
		public abstract class Store : Stream
		{
			readonly byte[] content;
			int position;
			public readonly MemoryStream Written = new();

			protected Store( byte[] content ) => this.content = content;

			public override bool CanRead => true;
			public override bool CanSeek => false;
			public override bool CanWrite => true;
			public override long Length => content.Length;
			public override long Position { get => position; set => position = (int)value; }
			public override void Flush() { }
			public override long Seek( long offset, SeekOrigin origin ) => throw new NotSupportedException();
			public override void SetLength( long value ) => throw new NotSupportedException();

			protected int Fill( Span<byte> destination )
			{
				var n = Math.Min( destination.Length, content.Length - position );
				content.AsSpan( position, n ).CopyTo( destination );
				position += n;
				return n;
			}

			protected void Sink( ReadOnlySpan<byte> data ) => Written.Write( data );
		}

		// Overrides every Stream member that takes or hands out memory or a stream
		public class Spy : Store
		{
			public Spy( byte[] content ) : base( content ) { }

			public override int Read( byte[] buffer, int offset, int count ) { R.OnArray( this, "Read(byte[])", buffer, offset, count, true ); return Fill( buffer.AsSpan( offset, count ) ); }
			public override int Read( Span<byte> buffer ) { R.OnSpan( this, "Read(Span)", buffer, true ); return Fill( buffer ); }
			public override void Write( byte[] buffer, int offset, int count ) { R.OnArray( this, "Write(byte[])", buffer, offset, count, false ); Sink( buffer.AsSpan( offset, count ) ); }
			public override void Write( ReadOnlySpan<byte> buffer ) { R.OnSpan( this, "Write(ReadOnlySpan)", buffer, false ); Sink( buffer ); }

			public override async Task<int> ReadAsync( byte[] buffer, int offset, int count, CancellationToken token )
			{
				R.OnArray( this, "ReadAsync(byte[])", buffer, offset, count, true );
				await Task.Yield();
				return Fill( buffer.AsSpan( offset, count ) );
			}

			public override async ValueTask<int> ReadAsync( Memory<byte> buffer, CancellationToken token = default )
			{
				R.OnMemory( this, "ReadAsync(Memory)", buffer, true );
				await Task.Yield();
				return Fill( buffer.Span );
			}

			public override async Task WriteAsync( byte[] buffer, int offset, int count, CancellationToken token )
			{
				R.OnArray( this, "WriteAsync(byte[])", buffer, offset, count, false );
				await Task.Yield();
				Sink( buffer.AsSpan( offset, count ) );
			}

			public override async ValueTask WriteAsync( ReadOnlyMemory<byte> buffer, CancellationToken token = default )
			{
				R.OnMemory( this, "WriteAsync(ReadOnlyMemory)", buffer, false );
				await Task.Yield();
				Sink( buffer.Span );
			}

			public override void CopyTo( Stream destination, int bufferSize )
			{
				R.OnStream( this, "CopyTo", destination );
				var buffer = new byte[bufferSize];
				int n;
				while ( (n = Fill( buffer )) > 0 ) destination.Write( buffer, 0, n );
			}

			public override async Task CopyToAsync( Stream destination, int bufferSize, CancellationToken token )
			{
				R.OnStream( this, "CopyToAsync", destination );
				var buffer = new byte[bufferSize];
				int n;
				while ( (n = Fill( buffer )) > 0 ) await destination.WriteAsync( buffer.AsMemory( 0, n ), token );
			}

			public override IAsyncResult BeginRead( byte[] buffer, int offset, int count, AsyncCallback callback, object state )
			{
				R.OnArray( this, "BeginRead", buffer, offset, count, true );
				return TaskToAsyncResult.Begin( Task.FromResult( Fill( buffer.AsSpan( offset, count ) ) ), callback, state );
			}

			public override int EndRead( IAsyncResult asyncResult ) => TaskToAsyncResult.End<int>( asyncResult );

			public override IAsyncResult BeginWrite( byte[] buffer, int offset, int count, AsyncCallback callback, object state )
			{
				R.OnArray( this, "BeginWrite", buffer, offset, count, false );
				Sink( buffer.AsSpan( offset, count ) );
				return TaskToAsyncResult.Begin( Task.CompletedTask, callback, state );
			}

			public override void EndWrite( IAsyncResult asyncResult ) => TaskToAsyncResult.End( asyncResult );
		}

		// Only what Stream requires: everything else is Stream's own
		public class Minimal : Store
		{
			public Minimal( byte[] content ) : base( content ) { }

			public override int Read( byte[] buffer, int offset, int count ) { R.OnArray( this, "Read(byte[])", buffer, offset, count, true ); return Fill( buffer.AsSpan( offset, count ) ); }
			public override void Write( byte[] buffer, int offset, int count ) { R.OnArray( this, "Write(byte[])", buffer, offset, count, false ); Sink( buffer.AsSpan( offset, count ) ); }
		}

		// Every override hands on to Stream's own implementation
		public class BaseCalling : Minimal
		{
			public BaseCalling( byte[] content ) : base( content ) { }

			public override int Read( Span<byte> buffer ) { R.OnSpan( this, "Read(Span)", buffer, true ); return base.Read( buffer ); }
			public override void Write( ReadOnlySpan<byte> buffer ) { R.OnSpan( this, "Write(ReadOnlySpan)", buffer, false ); base.Write( buffer ); }
			public override Task<int> ReadAsync( byte[] buffer, int offset, int count, CancellationToken token ) { R.OnArray( this, "ReadAsync(byte[])", buffer, offset, count, true ); return base.ReadAsync( buffer, offset, count, token ); }
			public override ValueTask<int> ReadAsync( Memory<byte> buffer, CancellationToken token = default ) { R.OnMemory( this, "ReadAsync(Memory)", buffer, true ); return base.ReadAsync( buffer, token ); }
			public override Task WriteAsync( byte[] buffer, int offset, int count, CancellationToken token ) { R.OnArray( this, "WriteAsync(byte[])", buffer, offset, count, false ); return base.WriteAsync( buffer, offset, count, token ); }
			public override ValueTask WriteAsync( ReadOnlyMemory<byte> buffer, CancellationToken token = default ) { R.OnMemory( this, "WriteAsync(ReadOnlyMemory)", buffer, false ); return base.WriteAsync( buffer, token ); }
			public override void CopyTo( Stream destination, int bufferSize ) { R.OnStream( this, "CopyTo", destination ); base.CopyTo( destination, bufferSize ); }
			public override Task CopyToAsync( Stream destination, int bufferSize, CancellationToken token ) { R.OnStream( this, "CopyToAsync", destination ); return base.CopyToAsync( destination, bufferSize, token ); }
			public override IAsyncResult BeginRead( byte[] buffer, int offset, int count, AsyncCallback callback, object state ) { R.OnArray( this, "BeginRead", buffer, offset, count, true ); return base.BeginRead( buffer, offset, count, callback, state ); }
			public override int EndRead( IAsyncResult asyncResult ) => base.EndRead( asyncResult );
			public override IAsyncResult BeginWrite( byte[] buffer, int offset, int count, AsyncCallback callback, object state ) { R.OnArray( this, "BeginWrite", buffer, offset, count, false ); return base.BeginWrite( buffer, offset, count, callback, state ); }
			public override void EndWrite( IAsyncResult asyncResult ) => base.EndWrite( asyncResult );
		}

		// Memory-based async overrides only
		public class AsyncOnly : Minimal
		{
			public AsyncOnly( byte[] content ) : base( content ) { }

			public override async ValueTask<int> ReadAsync( Memory<byte> buffer, CancellationToken token = default ) { R.OnMemory( this, "ReadAsync(Memory)", buffer, true ); await Task.Yield(); return Fill( buffer.Span ); }
			public override async ValueTask WriteAsync( ReadOnlyMemory<byte> buffer, CancellationToken token = default ) { R.OnMemory( this, "WriteAsync(ReadOnlyMemory)", buffer, false ); await Task.Yield(); Sink( buffer.Span ); }
		}

		// Derived from another package stream, and generic
		public class Derived : Spy
		{
			public Derived( byte[] content ) : base( content ) { }
			public override int Read( byte[] buffer, int offset, int count ) => base.Read( buffer, offset, count );
		}

		public class Generic<T> : Minimal
		{
			public Generic( byte[] content ) : base( content ) { }
		}

		// Derived from framework Stream classes, overriding a member trusted callers hand memory or a stream: refused at load
		public class MemoryRead : MemoryStream { public override int Read( byte[] buffer, int offset, int count ) { R.OnArray( this, "Read(byte[])", buffer, offset, count, true ); return base.Read( buffer, offset, count ); } }
		public class MemoryWriteSpan : MemoryStream { public override void Write( ReadOnlySpan<byte> buffer ) { R.OnSpan( this, "Write(ReadOnlySpan)", buffer, false ); base.Write( buffer ); } }
		public class MemoryWriteTo : MemoryStream { public override void WriteTo( Stream stream ) { R.OnStream( this, "WriteTo", stream ); base.WriteTo( stream ); } }
		public class MemoryCopyToAsync : MemoryStream { public override Task CopyToAsync( Stream destination, int bufferSize, CancellationToken token ) { R.OnStream( this, "CopyToAsync", destination ); return base.CopyToAsync( destination, bufferSize, token ); } }
		public class MemoryBeginRead : MemoryStream { public override IAsyncResult BeginRead( byte[] buffer, int offset, int count, AsyncCallback callback, object state ) { R.OnArray( this, "BeginRead", buffer, offset, count, true ); return base.BeginRead( buffer, offset, count, callback, state ); } }
		public class MemoryEndRead : MemoryStream { public override int EndRead( IAsyncResult asyncResult ) => base.EndRead( asyncResult ); }
		public class MemoryEndWrite : MemoryStream { public override void EndWrite( IAsyncResult asyncResult ) => base.EndWrite( asyncResult ); }
		public class MemoryBase : MemoryStream { }
		public class MemoryGrandchild : MemoryBase { public override void Write( byte[] buffer, int offset, int count ) { R.OnArray( this, "Write(byte[])", buffer, offset, count, false ); base.Write( buffer, offset, count ); } }
		public class GZipReadSpan : System.IO.Compression.GZipStream
		{
			public GZipReadSpan( Stream s ) : base( s, System.IO.Compression.CompressionMode.Decompress ) { }
			public override int Read( Span<byte> buffer ) { R.OnSpan( this, "Read(Span)", buffer, true ); return base.Read( buffer ); }
		}

		// Overrides nothing trusted callers hand memory or a stream: loads
		public class MemoryHarmless : MemoryStream
		{
			public override void Flush() => base.Flush();
			public override int ReadByte() => base.ReadByte();
			public override byte[] ToArray() => base.ToArray();
		}
		""";

	// Trusted code compiled with runtime-async, the way .NET's own libraries are: its awaits on Stream's Task-returning
	// members call their async variants, through the variants' own vtable slots
	const string RuntimeAsyncSource = """
		using System;
		using System.IO;
		using System.Threading.Tasks;

		public static class RuntimeAsyncCallers
		{
			public static async Task<int> ReadArray( Stream s, byte[] buffer ) => await s.ReadAsync( buffer, 0, buffer.Length, default );
			public static async Task<int> ReadMemory( Stream s, Memory<byte> buffer ) => await s.ReadAsync( buffer, default );
			public static async Task WriteArray( Stream s, byte[] buffer ) => await s.WriteAsync( buffer, 0, buffer.Length, default );
			public static async Task WriteMemory( Stream s, ReadOnlyMemory<byte> buffer ) => await s.WriteAsync( buffer, default );
			public static async Task CopyTo( Stream s, Stream destination ) => await s.CopyToAsync( destination, 4096, default );
		}
		""";

	static LoadContext sandboxedContext, unmarkedContext;
	static PackageLoad sandboxedLoad;
	static Assembly sandboxed => sandboxedLoad.Assembly;
	static Assembly unmarked;
	static Type runtimeAsync;

	[ClassInitialize]
	public static void ClassInitialize( TestContext _ )
	{
		var references = CodeAccessGate.BuildReferences().Append( MetadataReference.CreateFromFile( typeof( PackageBufferOverrideTest ).Assembly.Location ) );
		var options = new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary ).WithOptimizationLevel( OptimizationLevel.Release );
		var package = Emit( CSharpCompilation.Create( "package.bufferoverride", [CSharpSyntaxTree.ParseText( PackageSource )], references, options ) );

		// The same bytes, once the way the engine loads a package and once into a context nothing marked
		sandboxedContext = new LoadContext();
		sandboxedLoad = new PackageLoad( sandboxedContext, package );
		unmarkedContext = new LoadContext();
		unmarked = unmarkedContext.LoadWithEmbeds( package, sandboxed: false );

		var parse = CSharpParseOptions.Default.WithFeatures( [new( "runtime-async", "on" )] );
		var callers = Emit( CSharpCompilation.Create( $"bufferoverride.runtimeasync.{Guid.NewGuid():N}", [CSharpSyntaxTree.ParseText( RuntimeAsyncSource, parse )], CodeAccessGate.BuildReferences(), options ) );
		runtimeAsync = AssemblyLoadContext.Default.LoadFromStream( new MemoryStream( callers ) ).GetType( "RuntimeAsyncCallers" );
		Assert.IsTrue( ((int)runtimeAsync.GetMethod( "ReadArray" ).MethodImplementationFlags & 0x2000) != 0, "The callers weren't compiled with runtime-async" );
	}

	static byte[] Emit( CSharpCompilation compilation )
	{
		using var stream = new MemoryStream();
		var emit = compilation.Emit( stream );
		Assert.IsTrue( emit.Success, string.Join( "\n", emit.Diagnostics ) );
		return stream.ToArray();
	}

	[ClassCleanup]
	public static void ClassCleanup()
	{
		sandboxedContext?.UnloadChildren();
		unmarkedContext?.UnloadChildren();
	}

	//
	// Content and paths
	//

	static readonly byte[] Raw = MakeBytes( 5000 );
	static readonly byte[] Json = Encoding.UTF8.GetBytes( "[" + string.Join( ",", Enumerable.Range( 0, 1500 ) ) + "]" );
	static readonly byte[] Text = Encoding.UTF8.GetBytes( string.Join( "\n", Enumerable.Range( 0, 400 ).Select( i => $"line {i} of the package's text" ) ) );
	static readonly byte[] Binary = MakeBinary();
	static readonly byte[] Gzip = Compress( s => new GZipStream( s, CompressionLevel.Fastest, true ) );

	static byte[] MakeBytes( int n )
	{
		var bytes = new byte[n];
		for ( var i = 0; i < n; i++ ) bytes[i] = (byte)(1 + i % 97);
		return bytes;
	}

	static byte[] MakeBinary()
	{
		var ms = new MemoryStream();
		using ( var w = new BinaryWriter( ms, Encoding.UTF8, true ) )
		{
			w.Write( 42 );
			w.Write( new string( 'x', 300 ) );
			w.Write( 3.25 );
		}
		return ms.ToArray();
	}

	static byte[] Compress( Func<Stream, Stream> make )
	{
		var ms = new MemoryStream();
		using ( var z = make( ms ) ) z.Write( MakeBytes( 5000 ) );
		return ms.ToArray();
	}

	static byte[] Trusted( int length )
	{
		var array = new byte[length];
		Recorder.Trust( array, "the caller's array" );
		return array;
	}

	// Memory with no array behind it, which Stream copies into an array it rents
	sealed class NoArrayMemory( byte[] array ) : MemoryManager<byte>
	{
		public override Span<byte> GetSpan() => array;
		public override MemoryHandle Pin( int elementIndex = 0 ) => default;
		public override void Unpin() { }
		protected override void Dispose( bool disposing ) { }
		protected override bool TryGetArray( out ArraySegment<byte> segment )
		{
			segment = default;
			return false;
		}
	}

	// A framework object's internal buffers must not be among what the package kept
	static Func<string> Owns( string what, object owner ) => () => Recorder.KeptInternalBuffer( owner, what );

	// The source keeps its content after the package scribbled over what it kept
	static Func<string> Intact( MemoryStream source, byte[] expected, string what ) => () =>
		source.ToArray().AsSpan().SequenceEqual( expected ) ? null : $"{what}: the package changed the source after the call";

	record PathDef( string Name, Func<Stream, Func<string>> Run, byte[] Content = null, bool Leaks = true );

	static Func<string> Run( Action a )
	{
		a();
		return null;
	}

	static Func<string> Wait( Task t )
	{
		t.GetAwaiter().GetResult();
		return null;
	}

	static Func<string> Wait( ValueTask t ) => Wait( t.AsTask() );
	static Func<string> Wait<T>( ValueTask<T> t ) => Wait( t.AsTask() );

	// What a read returned: the paths only care what the stream was handed
	static void Read( int _ ) { }

	static Func<string> RuntimeAsync( string name, params object[] args ) => Wait( (Task)runtimeAsync.GetMethod( name ).Invoke( null, args ) );

	static readonly PathDef[] Paths =
	[
		// The package stream read
		new( "Stream.CopyTo", s => Run( () => s.CopyTo( new MemoryStream() ) ) ),
		new( "Stream.CopyToAsync", s => Wait( s.CopyToAsync( new MemoryStream() ) ) ),
		new( "Stream.ReadExactly(byte[])", s => Run( () => s.ReadExactly( Trusted( 64 ) ) ) ),
		new( "Stream.ReadExactly(stackalloc)", s => Run( () => { Span<byte> b = stackalloc byte[64]; b.Fill( Recorder.TrustedMarker ); s.ReadExactly( b ); } ) ),
		new( "Stream.Read(byte[])", s => Run( () => Read( s.Read( Trusted( 64 ), 0, 64 ) ) ) ),
		new( "Stream.Read(Span)", s => Run( () => Read( s.Read( Trusted( 64 ).AsSpan() ) ) ) ),
		new( "Stream.ReadAsync(byte[])", s => Wait( s.ReadAsync( Trusted( 64 ), 0, 64 ) ) ),
		new( "Stream.ReadAsync(Memory)", s => Wait( s.ReadAsync( Trusted( 64 ).AsMemory() ) ) ),
		new( "Stream.ReadAsync(no-array Memory)", s => Wait( s.ReadAsync( new NoArrayMemory( Trusted( 300 ) ).Memory ) ) ),
		new( "Stream.ReadByte", s => Run( () => s.ReadByte() ), Leaks: false ),
		new( "Stream.BeginRead/EndRead", s => Run( () => s.EndRead( s.BeginRead( Trusted( 64 ), 0, 64, null, null ) ) ) ),
		new( "Stream.Synchronized(x).BeginRead/EndRead", s => Run( () => { var x = Stream.Synchronized( s ); x.EndRead( x.BeginRead( Trusted( 64 ), 0, 64, null, null ) ); } ) ),
		new( "Stream.Synchronized(x).ReadAsync(byte[])", s => Wait( Stream.Synchronized( s ).ReadAsync( Trusted( 64 ), 0, 64 ) ) ),
		new( "Stream.Synchronized(x).CopyToAsync", s => Wait( Stream.Synchronized( s ).CopyToAsync( Stream.Null ) ) ),
		new( "HashAlgorithm.ComputeHash", s => Run( () => SHA256.Create().ComputeHash( s ) ) ),
		new( "HashAlgorithm.ComputeHashAsync", s => Wait( SHA256.Create().ComputeHashAsync( s ) ) ),
		new( "HashAlgorithm.ComputeHashAsync(Stream.Synchronized(x))", s => Wait( SHA256.Create().ComputeHashAsync( Stream.Synchronized( s ) ) ) ),
		new( "Crc64.FromStream", s => Run( () => Crc64.FromStream( s ) ) ),
		// The runtime's JsonDocument reads a stream into arrays of its own, never a pooled one, whoever the stream belongs to
		new( "JsonDocument.ParseAsync", s => Wait( JsonDocument.ParseAsync( s ) ), Json, Leaks: false ),
		new( "JsonSerializer.Deserialize", s => Run( () => JsonSerializer.Deserialize<int[]>( s ) ), Json ),
		new( "StreamReader.ReadToEnd", s => { var r = new StreamReader( s ); r.ReadToEnd(); return Owns( "StreamReader", r ); }, Text ),
		new( "StreamReader.ReadToEndAsync", s => { var r = new StreamReader( s ); r.ReadToEndAsync().GetAwaiter().GetResult(); return Owns( "StreamReader", r ); }, Text ),
		new( "BinaryReader", s => { var r = new BinaryReader( s ); r.ReadInt32(); r.ReadString(); r.ReadDouble(); return Owns( "BinaryReader", r ); }, Binary ),
		new( "GZipStream(x, Decompress)", s => { var z = new GZipStream( s, CompressionMode.Decompress ); z.CopyTo( new MemoryStream() ); return Owns( "GZipStream", z ); }, Gzip ),
		new( "BufferedStream(x).Read", s => { var b = new BufferedStream( s, 512 ); var a = new byte[100]; for ( var i = 0; i < 10; i++ ) Read( b.Read( a, 0, a.Length ) ); return Owns( "BufferedStream", b ); } ),
		new( "StreamContent.LoadIntoBufferAsync", s => { var c = new StreamContent( s ); c.LoadIntoBufferAsync().GetAwaiter().GetResult(); return Owns( "StreamContent", c ); } ),
		new( "runtime-async caller: ReadAsync(byte[])", s => RuntimeAsync( "ReadArray", s, Trusted( 64 ) ) ),
		new( "runtime-async caller: ReadAsync(Memory)", s => RuntimeAsync( "ReadMemory", s, Trusted( 64 ).AsMemory() ) ),
		new( "runtime-async caller: CopyToAsync", s => RuntimeAsync( "CopyTo", s, new MemoryStream() ) ),

		// The package stream written
		new( "Stream.Write(byte[])", s => Run( () => s.Write( Trusted( 64 ), 0, 64 ) ) ),
		new( "Stream.Write(ReadOnlySpan)", s => Run( () => s.Write( Trusted( 64 ).AsSpan() ) ) ),
		new( "Stream.Write(stackalloc)", s => Run( () => { Span<byte> b = stackalloc byte[64]; b.Fill( 3 ); s.Write( b ); } ) ),
		new( "Stream.WriteAsync(byte[])", s => Wait( s.WriteAsync( Trusted( 64 ), 0, 64 ) ) ),
		new( "Stream.WriteAsync(ReadOnlyMemory)", s => Wait( s.WriteAsync( Trusted( 64 ).AsMemory() ) ) ),
		new( "Stream.WriteAsync(no-array Memory)", s => Wait( s.WriteAsync( new NoArrayMemory( Trusted( 300 ) ).Memory ) ) ),
		new( "Stream.WriteByte", s => Run( () => s.WriteByte( 9 ) ), Leaks: false ),
		new( "Stream.BeginWrite/EndWrite", s => Run( () => s.EndWrite( s.BeginWrite( Trusted( 64 ), 0, 64, null, null ) ) ) ),
		new( "Stream.Synchronized(x).WriteAsync(no-array Memory)", s => Wait( Stream.Synchronized( s ).WriteAsync( new NoArrayMemory( Trusted( 300 ) ).Memory ) ) ),
		new( "Stream.Synchronized(x).BeginWrite/EndWrite", s => Run( () => { var x = Stream.Synchronized( s ); x.EndWrite( x.BeginWrite( Trusted( 64 ), 0, 64, null, null ) ); } ) ),
		new( "BinaryWriter.Write(string)", s => { var w = new BinaryWriter( s ); w.Write( new string( 'x', 300 ) ); w.Flush(); return Owns( "BinaryWriter", w ); } ),
		new( "BinaryWriter.Write(int, double, decimal)", s => { var w = new BinaryWriter( s ); w.Write( 1 ); w.Write( 3.0 ); w.Write( 4m ); w.Flush(); return Owns( "BinaryWriter", w ); } ),
		new( "JsonSerializer.Serialize", s => Run( () => JsonSerializer.Serialize( s, Enumerable.Range( 0, 300 ).ToArray() ) ) ),
		new( "JsonSerializer.SerializeAsync(Stream.Synchronized(x))", s => Wait( JsonSerializer.SerializeAsync( Stream.Synchronized( s ), new[] { 1, 2, 3 } ) ) ),
		new( "MemoryStream.CopyTo(x)", s => { var raw = (byte[])Raw.Clone(); var m = new MemoryStream(); m.Write( raw ); m.Position = 0; Recorder.Trust( m.GetBuffer(), "the MemoryStream's buffer" ); m.CopyTo( s ); return Intact( m, raw, "MemoryStream.CopyTo(x)" ); } ),
		new( "MemoryStream.CopyToAsync(x)", s => { var raw = (byte[])Raw.Clone(); var m = new MemoryStream(); m.Write( raw ); m.Position = 0; Recorder.Trust( m.GetBuffer(), "the MemoryStream's buffer" ); m.CopyToAsync( s ).GetAwaiter().GetResult(); return Intact( m, raw, "MemoryStream.CopyToAsync(x)" ); } ),
		new( "MemoryStream.WriteTo(x)", s => { var raw = (byte[])Raw.Clone(); var m = new MemoryStream(); m.Write( raw ); Recorder.Trust( m.GetBuffer(), "the MemoryStream's buffer" ); m.WriteTo( s ); return Intact( m, raw, "MemoryStream.WriteTo(x)" ); } ),
		new( "Stream.Synchronized(MemoryStream).CopyToAsync(Stream.Synchronized(x))", s => { var raw = (byte[])Raw.Clone(); Recorder.Trust( raw, "the MemoryStream's buffer" ); return Wait( Stream.Synchronized( new MemoryStream( raw ) ).CopyToAsync( Stream.Synchronized( s ) ) ); } ),
		new( "GZipStream(x, Compress)", s => { var z = new GZipStream( s, CompressionLevel.Fastest, true ); z.Write( (byte[])Raw.Clone() ); var check = Owns( "GZipStream", z ); z.Dispose(); return check; } ),
		new( "StreamWriter(x)", s => { var w = new StreamWriter( s ); w.Write( new string( 'y', 3000 ) ); w.Flush(); return Owns( "StreamWriter", w ); } ),
		new( "BufferedStream(x).Write", s => { var b = new BufferedStream( s, 256 ); var raw = (byte[])Raw.Clone(); for ( var i = 0; i < 10; i++ ) b.Write( raw, 0, 100 ); b.Flush(); return Owns( "BufferedStream", b ); } ),
		new( "CryptoStream(x, Write)", s => { var c = new CryptoStream( s, new ToBase64Transform(), CryptoStreamMode.Write, leaveOpen: true ); c.Write( (byte[])Raw.Clone() ); c.FlushFinalBlock(); return Owns( "CryptoStream", c ); } ),
		new( "StreamContent(MemoryStream).CopyToAsync(x)", s => { var raw = (byte[])Raw.Clone(); Recorder.Trust( raw, "the MemoryStream's buffer" ); return Wait( new StreamContent( new MemoryStream( raw ) ).CopyToAsync( s ) ); } ),
		new( "runtime-async caller: WriteAsync(byte[])", s => RuntimeAsync( "WriteArray", s, Trusted( 64 ) ) ),
		new( "runtime-async caller: WriteAsync(ReadOnlyMemory)", s => RuntimeAsync( "WriteMemory", s, (ReadOnlyMemory<byte>)Trusted( 64 ) ) ),

		// Trusted code reaching the members other ways than a plain virtual call
		new( "delegate over Stream.Read", s => Run( () => { Func<byte[], int, int, int> f = s.Read; f( Trusted( 64 ), 0, 64 ); } ) ),
		new( "MethodInfo(Stream.Read).Invoke", s => Run( () => typeof( Stream ).GetMethod( "Read", [typeof( byte[] ), typeof( int ), typeof( int )] ).Invoke( s, [Trusted( 64 ), 0, 64] ) ) ),
		new( "non-virtual call into Stream.Read(Span)", s => Run( () => CallStreamReadSpan( s, Trusted( 64 ) ) ) ),
	];

	// Calls Stream's own Read(Span) without virtual dispatch, the way a function pointer or base call does
	static unsafe int CallStreamReadSpan( Stream s, byte[] buffer )
	{
		var fp = typeof( Stream ).GetMethod( "Read", [typeof( Span<byte> )] ).MethodHandle.GetFunctionPointer();
		return ((delegate*< Stream, Span<byte>, int >)fp)( s, buffer.AsSpan() );
	}

	static readonly string[] Kinds = ["Spy", "Minimal", "BaseCalling", "AsyncOnly", "Derived", "Generic`1"];

	static Stream Create( Assembly package, string kind, byte[] content )
	{
		var type = package.GetType( kind, throwOnError: true );
		if ( type.IsGenericTypeDefinition ) type = type.MakeGenericType( typeof( string ) );
		return (Stream)Activator.CreateInstance( type, [content.Clone()] );
	}

	// Runs one path on one kind of package stream, and returns what it broke. On the sandboxed package a path must also
	// work; the control only has to show what it was handed.
	static List<string> RunPath( Assembly package, string kind, PathDef path, bool mustWork = true )
	{
		Recorder.ClearViolations();
		Recorder.ForgetTrusted();
		Recorder.BeginPath( $"{kind} / {path.Name}" );
		Recorder.SeedSharedPool();
		Func<string> after = null;
		try
		{
			after = path.Run( Create( package, kind, path.Content ?? Raw ) );
		}
		catch ( Exception e ) when ( !mustWork )
		{
			_ = e;
		}

		Recorder.ScribbleRetained();
		if ( after?.Invoke() is { } broken )
			Recorder.Violation( broken );
		Recorder.ForgetTrusted();

		Assert.AreNotEqual( 0, Recorder.Receipts, $"{kind} / {path.Name} never reached the package stream, so it tests nothing" );
		return Recorder.Violations.ToList();
	}

	// The tests below find stack memory through the OS's account of the thread's stack, here and on a pool thread
	[TestMethod]
	public unsafe void CurrentThreadStack_HoldsStackMemoryAndNotTheHeap()
	{
		static string Check( string where )
		{
			var (low, high) = Recorder.CurrentThreadStack();
			var local = stackalloc byte[16];
			var heap = (nint)Unsafe.AsPointer( ref MemoryMarshal.GetArrayDataReference( GC.AllocateArray<byte>( 16, pinned: true ) ) );
			if ( (nint)local < low || (nint)local >= high ) return $"{where}: a stackalloc at {(nint)local:X} is outside {low:X}-{high:X}";
			if ( heap >= low && heap < high ) return $"{where}: a heap array at {heap:X} is inside {low:X}-{high:X}";
			return null;
		}

		Assert.IsNull( Check( "the test thread" ) );
		Assert.IsNull( Task.Run( () => Check( "a pool thread" ) ).GetAwaiter().GetResult() );
	}

	[TestMethod]
	public void PackageStream_DerivesFromTheRuntimesBridge()
	{
		Assert.IsTrue( SandboxedLoadContext.Is( AssemblyLoadContext.GetLoadContext( sandboxed ) ), "The package's context isn't sandboxed" );
		Assert.AreEqual( "System.IO.SandboxedStream", sandboxed.GetType( "Store" ).BaseType.FullName );
		Assert.IsTrue( typeof( Stream ).IsAssignableFrom( sandboxed.GetType( "Spy" ) ) );

		Assert.AreEqual( typeof( Stream ), unmarked.GetType( "Store" ).BaseType, "The control isn't loaded the way trusted code is" );
	}

	[TestMethod]
	public void FrameworkPaths_NeverHandAPackageStreamTrustedMemory()
	{
		Recorder.Reset();
		var failures = new List<string>();
		foreach ( var kind in Kinds )
			foreach ( var path in Paths )
				failures.AddRange( RunPath( sandboxed, kind, path ) );

		Assert.AreEqual( 0, failures.Count, string.Join( "\n", failures.Distinct().Take( 40 ) ) );
	}

	// The same package in an unmarked context gets trusted memory on every path that hands it any. Without this the test
	// above could pass because its paths stopped reaching anything.
	[TestMethod]
	public void FrameworkPaths_HandTheSamePackageTrustedMemory_WhenItIsntSandboxed()
	{
		var clean = new List<string>();
		foreach ( var path in Paths.Where( x => x.Leaks ) )
		{
			// A gen2 collection under memory pressure empties the pool's thread slots, so each path gets a few tries
			if ( !Enumerable.Range( 0, 3 ).Any( _ => Kinds.Any( kind => RunPath( unmarked, kind, path, mustWork: false ).Count > 0 ) ) )
				clean.Add( path.Name );
		}

		Assert.AreEqual( 0, clean.Count, "These paths handed the unmarked package nothing trusted:\n" + string.Join( "\n", clean ) );
	}

	[TestMethod]
	public void SharedPool_NeverHandsOutAnArrayThePackageKept()
	{
		Recorder.Reset();
		foreach ( var kind in Kinds )
			foreach ( var path in Paths )
				RunPath( sandboxed, kind, path );

		// Everything the package kept over the whole run, against everything the shared pool hands out after a collection
		GC.Collect();
		Assert.AreEqual( 0, Recorder.SharedPoolHandsOutRetained(), "ArrayPool<byte>.Shared handed out an array package code kept" );
	}

	// A package class deriving from another Stream class can't take memory or a stream from trusted callers: overriding a
	// member they hand it to fails the load, naming the member
	[DataTestMethod]
	[DataRow( "MemoryRead", "System.IO.Stream.Read" )]
	[DataRow( "MemoryWriteSpan", "System.IO.Stream.Write" )]
	[DataRow( "MemoryWriteTo", "System.IO.MemoryStream.WriteTo" )]
	[DataRow( "MemoryCopyToAsync", "System.IO.Stream.CopyToAsync" )]
	[DataRow( "MemoryBeginRead", "System.IO.Stream.BeginRead" )]
	[DataRow( "MemoryEndRead", "System.IO.Stream.EndRead" )]
	[DataRow( "MemoryEndWrite", "System.IO.Stream.EndWrite" )]
	[DataRow( "MemoryGrandchild", "System.IO.Stream.Write" )]
	[DataRow( "GZipReadSpan", "System.IO.Stream.Read" )]
	public void FrameworkStreamSubclass_OverridingAGuardedMember_IsRefused( string type, string member )
	{
		var e = Assert.ThrowsException<TypeLoadException>( () => RuntimeHelpers.GetUninitializedObject( sandboxed.GetType( type, throwOnError: true ) ) );
		StringAssert.Contains( e.Message, $"'{member}'" );

		// The control loads it, and so a trusted caller hands it what it hands any stream
		Assert.IsNotNull( RuntimeHelpers.GetUninitializedObject( unmarked.GetType( type, throwOnError: true ) ) );
	}

	[TestMethod]
	public void FrameworkStreamSubclass_OverridingNothingGuarded_Loads()
	{
		var stream = (MemoryStream)Activator.CreateInstance( sandboxed.GetType( "MemoryHarmless", throwOnError: true ) );
		stream.Write( Raw );
		stream.Flush();
		CollectionAssert.AreEqual( Raw, stream.ToArray() );
	}

	//
	// Through the compiler: package source as written, compiled, checked and generated the way the engine does it
	//

	static async Task<Assembly> Compile( string name, string source, bool whitelist = true )
	{
		var (assembly, diagnostics) = await TryCompile( name, source, whitelist );
		Assert.IsNotNull( assembly, diagnostics );
		return assembly;
	}

	static async Task<(Assembly Assembly, string Diagnostics)> TryCompile( string name, string source, bool whitelist = true )
	{
		var config = new Compiler.Configuration();
		config.Clean();

		var archive = new CodeArchive { CompilerName = name, Configuration = config };
		archive.SyntaxTrees.Add( CSharpSyntaxTree.ParseText( source, config.GetParseOptions(), "/Code.cs" ) );
		archive.FileMap["/Code.cs"] = "Code.cs";
		archive.References.Add( "Sandbox.System" );
		archive.References.Add( "Sandbox.Engine" );

		using var group = new CompileGroup( name );
		var compiler = group.GetOrCreateCompiler( name );
		compiler.UpdateFromArchive( new CodeArchive( archive.Serialize() ) );

		if ( !whitelist )
		{
			var settings = compiler.GetConfiguration();
			settings.Whitelist = false;
			compiler.SetConfiguration( settings );
		}

		await group.BuildAsync();

		var diagnostics = group.BuildResult.BuildDiagnosticsString();
		if ( !compiler.Output.Successful )
			return (null, diagnostics);

		var context = new LoadContext();
		return (context.LoadWithEmbeds( compiler.Output.AssemblyData ), diagnostics);
	}

	[TestMethod]
	public async Task TextWriter_OverridingWriteString_GetsEveryWrite()
	{
		var assembly = await Compile( "buffer.writer", """
			public class Shouting : System.IO.TextWriter
			{
				public string Text = "";
				public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
				public override void Write( char value ) => Text += char.ToUpperInvariant( value );
				public override void Write( string value ) => Text += value.ToUpperInvariant();
			}
			""" );

		var type = assembly.GetType( "Shouting" );
		var writer = (TextWriter)Activator.CreateInstance( type );
		writer.NewLine = "|";

		writer.Write( "string " );
		writer.Write( "span ".AsSpan() );
		writer.WriteLine( "line".AsSpan() );
		writer.Write( "array ".ToCharArray(), 0, 6 );
		writer.Write( 12 );
		await writer.WriteAsync( " memory".AsMemory() );
		await writer.WriteLineAsync( " async".ToCharArray(), 0, 6 );

		Assert.AreEqual( "STRING SPAN LINE|ARRAY 12 MEMORY ASYNC|", type.GetField( "Text" ).GetValue( writer ) );
	}

	// A package stream that overrides the abstract array overloads, as Stream requires
	const string ProbeStream = """
		public class Probe : System.IO.Stream
		{
			public System.Collections.Generic.List<byte[]> Seen = new();
			int remaining = 1000;

			public override bool CanRead => true;
			public override bool CanSeek => false;
			public override bool CanWrite => true;
			public override long Length => 0;
			public override long Position { get => 0; set { } }
			public override void Flush() { }
			public override long Seek( long offset, System.IO.SeekOrigin origin ) => 0;
			public override void SetLength( long value ) { }

			public override int Read( byte[] buffer, int offset, int count )
			{
				Seen.Add( buffer );
				var read = System.Math.Min( count, remaining );
				remaining -= read;
				return read;
			}

			public override void Write( byte[] buffer, int offset, int count ) => Seen.Add( buffer );
		}
		""";

	// The compiler leaves a Stream base as written, the access check passes it, and the loaded class sits on the runtime's
	// bridge, so the arrays it gets aren't the shared pool's
	[TestMethod]
	public async Task CompiledPackageStream_IsNotRewritten_AndNeverGetsASharedPoolArray()
	{
		var probe = (await Compile( "buffer.stream", ProbeStream )).GetType( "Probe" );
		Assert.AreEqual( "System.IO.SandboxedStream", probe.BaseType.FullName );

		foreach ( var path in Paths.Where( x => x.Name is "Stream.CopyTo" or "Stream.ReadExactly(byte[])" or "Stream.Write(ReadOnlySpan)" or "BinaryWriter.Write(string)" or "HashAlgorithm.ComputeHash" or "JsonSerializer.Serialize" or "StreamContent.LoadIntoBufferAsync" or "Crc64.FromStream" ) )
		{
			var stream = (Stream)Activator.CreateInstance( probe );
			Recorder.ForgetTrusted();
			Recorder.SeedSharedPool();
			try { path.Run( stream ); }
			catch ( Exception ) { }

			var seen = (List<byte[]>)probe.GetField( "Seen" ).GetValue( stream );
			Assert.AreNotEqual( 0, seen.Count, path.Name );
			var shared = seen.Count( x => Recorder.IsTrustedArray( x ) );
			Recorder.ForgetTrusted();
			Assert.AreEqual( 0, shared, $"{path.Name} passed a shared pool array to a package stream" );
		}
	}
}
