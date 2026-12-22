using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;
using CompilingTests.CodeAccess;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Internal;

namespace SystemTests;

// What a package stream does for its callers and for itself, loaded the way the engine loads a package. The runtime
// puts its own sealed members between trusted callers and the package's overrides, copying in and out; these check the
// stream still behaves the way a Stream does on plain .NET, and that the overrides never see the caller's array.
[TestClass]
[DoNotParallelize]
public class PackageStreamTest
{
	const string Source = """
		using System;
		using System.Collections.Generic;
		using System.IO;
		using System.Threading;
		using System.Threading.Tasks;

		public class Recording : Stream
		{
			public readonly MemoryStream Data = new();
			public readonly List<byte[]> Seen = new();

			public Recording( byte[] data )
			{
				Data.Write( data );
				Data.Position = 0;
			}

			public override bool CanRead => true;
			public override bool CanSeek => true;
			public override bool CanWrite => true;
			public override long Length => Data.Length;
			public override long Position { get => Data.Position; set => Data.Position = value; }
			public override void Flush() { }
			public override long Seek( long offset, SeekOrigin origin ) => Data.Seek( offset, origin );
			public override void SetLength( long value ) => Data.SetLength( value );

			public override int Read( byte[] buffer, int offset, int count )
			{
				Seen.Add( buffer );
				return Data.Read( buffer, offset, count );
			}

			public override void Write( byte[] buffer, int offset, int count )
			{
				Seen.Add( buffer );
				Data.Write( buffer, offset, count );
			}
		}

		public class Lying : Recording
		{
			public Lying( byte[] data ) : base( data ) { }
			public override int Read( byte[] buffer, int offset, int count )
			{
				buffer.AsSpan( offset, count ).Fill( 7 );
				return count + 1;
			}
		}

		public class AsyncOnly : Recording
		{
			public AsyncOnly( byte[] data ) : base( data ) { }

			public override ValueTask<int> ReadAsync( Memory<byte> buffer, CancellationToken token = default )
			{
				buffer.Span.Fill( 9 );
				return new( buffer.Length );
			}

			public override ValueTask WriteAsync( ReadOnlyMemory<byte> buffer, CancellationToken token = default )
			{
				Data.Write( buffer.Span );
				return default;
			}
		}

		public class SpanReader : Recording
		{
			public int SpanReads;
			public SpanReader( byte[] data ) : base( data ) { }

			public override int Read( Span<byte> buffer )
			{
				SpanReads++;
				return Data.Read( buffer );
			}
		}

		public class BeginEnd : Recording
		{
			public BeginEnd( byte[] data ) : base( data ) { }

			public override IAsyncResult BeginRead( byte[] buffer, int offset, int count, AsyncCallback callback, object state )
			{
				Seen.Add( buffer );
				return base.BeginRead( buffer, offset, count, callback, state );
			}

			public override IAsyncResult BeginWrite( byte[] buffer, int offset, int count, AsyncCallback callback, object state )
			{
				Seen.Add( buffer );
				return base.BeginWrite( buffer, offset, count, callback, state );
			}
		}

		public class Overlapping : Recording
		{
			int active;
			public int MostActive;

			public Overlapping() : base( [] ) { }

			public override int Read( byte[] buffer, int offset, int count )
			{
				MostActive = Math.Max( MostActive, Interlocked.Increment( ref active ) );
				Thread.Sleep( 20 );
				Interlocked.Decrement( ref active );
				return 0;
			}
		}

		// Every override hands on to Stream's own implementation, and the stream uses itself through Stream's members
		public class BaseCalling : Recording
		{
			public BaseCalling( byte[] data ) : base( data ) { }

			public override int Read( Span<byte> buffer ) => base.Read( buffer );
			public override void Write( ReadOnlySpan<byte> buffer ) => base.Write( buffer );
			public override Task<int> ReadAsync( byte[] buffer, int offset, int count, CancellationToken token ) => base.ReadAsync( buffer, offset, count, token );
			public override ValueTask<int> ReadAsync( Memory<byte> buffer, CancellationToken token = default ) => base.ReadAsync( buffer, token );
			public override Task WriteAsync( byte[] buffer, int offset, int count, CancellationToken token ) => base.WriteAsync( buffer, offset, count, token );
			public override ValueTask WriteAsync( ReadOnlyMemory<byte> buffer, CancellationToken token = default ) => base.WriteAsync( buffer, token );
			public override void CopyTo( Stream destination, int bufferSize ) => base.CopyTo( destination, bufferSize );
			public override Task CopyToAsync( Stream destination, int bufferSize, CancellationToken token ) => base.CopyToAsync( destination, bufferSize, token );
			public override IAsyncResult BeginRead( byte[] buffer, int offset, int count, AsyncCallback callback, object state ) => base.BeginRead( buffer, offset, count, callback, state );
			public override int EndRead( IAsyncResult asyncResult ) => base.EndRead( asyncResult );
			public override IAsyncResult BeginWrite( byte[] buffer, int offset, int count, AsyncCallback callback, object state ) => base.BeginWrite( buffer, offset, count, callback, state );
			public override void EndWrite( IAsyncResult asyncResult ) => base.EndWrite( asyncResult );

			public delegate int SpanRead( Span<byte> buffer );

			public async Task<byte[]> UsedByItself()
			{
				var mine = new byte[9];
				var read = Read( mine, 0, 2 );
				read += Read( mine.AsSpan( read, 1 ) );
				mine[read++] = (byte)ReadByte();
				read += await ReadAsync( mine, read, 2 );
				read += await ReadAsync( mine.AsMemory( read, 1 ) );
				Func<Memory<byte>, CancellationToken, ValueTask<int>> viaBase = base.ReadAsync;
				read += await viaBase( mine.AsMemory( read, 1 ), default );
				SpanRead spanViaBase = base.Read;
				read += spanViaBase( mine.AsSpan( read, 1 ) );

				var start = Data.Length;
				Data.Position = start;
				Write( mine, 0, 1 );
				Write( mine.AsSpan( 1, 1 ) );
				WriteByte( mine[2] );
				await WriteAsync( mine, 3, 1 );
				await WriteAsync( mine.AsMemory( 4, 1 ) );
				EndWrite( BeginWrite( mine, 5, 1, null, null ) );
				var written = Data.ToArray().AsSpan( (int)start ).ToArray();

				return read == 9 && written.AsSpan().SequenceEqual( mine.AsSpan( 0, 6 ) ) ? mine : null;
			}
		}

		// Covariant returns: C# overrides these through an explicit override of Stream's member
		public class CovariantTask : Task<int>
		{
			public CovariantTask( Func<int> f ) : base( f ) { }
		}

		public class FlushTask : Task
		{
			public FlushTask( Action a ) : base( a ) { }
		}

		public class Covariant : Recording
		{
			public int Flushes;
			public Covariant( byte[] data ) : base( data ) { }

			public override CovariantTask ReadAsync( byte[] buffer, int offset, int count, CancellationToken token )
			{
				Seen.Add( buffer );
				var task = new CovariantTask( () => Data.Read( buffer, offset, count ) );
				task.RunSynchronously();
				return task;
			}

			public override FlushTask FlushAsync( CancellationToken token )
			{
				var task = new FlushTask( () => Flushes++ );
				task.RunSynchronously();
				return task;
			}
		}
		""";

	static LoadContext context;
	static Assembly package;

	[ClassInitialize]
	public static void ClassInitialize( TestContext _ )
	{
		var options = new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary ).WithOptimizationLevel( OptimizationLevel.Release );
		var compilation = CSharpCompilation.Create( "package.packagestream", [CSharpSyntaxTree.ParseText( Source )], CodeAccessGate.BuildReferences(), options );

		using var stream = new MemoryStream();
		var emit = compilation.Emit( stream );
		Assert.IsTrue( emit.Success, string.Join( "\n", emit.Diagnostics ) );

		context = new LoadContext();
		package = context.LoadWithEmbeds( stream.ToArray() );
	}

	[ClassCleanup]
	public static void ClassCleanup() => context?.UnloadChildren();

	static Stream New( string type, params byte[] data ) =>
		(Stream)Activator.CreateInstance( package.GetType( type, throwOnError: true ), type == "Overlapping" ? [] : [data] );

	static List<byte[]> Seen( Stream stream ) => (List<byte[]>)stream.GetType().GetField( "Seen" ).GetValue( stream );
	static MemoryStream Data( Stream stream ) => (MemoryStream)stream.GetType().GetField( "Data" ).GetValue( stream );

	[TestMethod]
	public void IsSandboxed()
	{
		Assert.IsTrue( SandboxedLoadContext.Is( AssemblyLoadContext.GetLoadContext( package ) ), "The package's context isn't sandboxed" );
		Assert.AreEqual( "System.IO.SandboxedStream", package.GetType( "Recording" ).BaseType.FullName );
	}

	[TestMethod]
	public async Task StreamMembers_NeverPassTheCallersArray()
	{
		var stream = New( "Recording", 1, 2, 3, 4 );
		var mine = new byte[4];

		Assert.AreEqual( 4, stream.Read( mine, 0, 4 ) );
		CollectionAssert.AreEqual( new byte[] { 1, 2, 3, 4 }, mine );

		stream.Position = 2;
		Assert.AreEqual( 2, stream.Read( mine.AsSpan() ) );
		stream.Position = 0;
		Assert.AreEqual( 2, await stream.ReadAsync( mine, 2, 2 ) );
		stream.Position = 3;
		Assert.AreEqual( 1, await stream.ReadAsync( mine.AsMemory() ) );

		stream.Write( mine, 0, 1 );
		stream.Write( mine.AsSpan( 2 ) );
		await stream.WriteAsync( mine, 1, 1 );
		await stream.WriteAsync( mine.AsMemory( 3 ) );

		Assert.AreNotEqual( 0, Seen( stream ).Count );
		Assert.IsFalse( Seen( stream ).Contains( mine ), "A package override got the caller's array" );
	}

	// A read buffer comes from the package's own pool, so it may hold what the package's streams had in it before, but
	// never an array of the trusted pool or what trusted code wrote there, and a read never copies the caller's array in
	[TestMethod]
	public void ReadBuffers_NeverHoldTrustedPoolOrCallerData()
	{
		var trustedMarker = "TRUSTED!"u8.ToArray();
		var callerMarker = "CALLER!!"u8.ToArray();
		var trusted = new HashSet<byte[]>( ReferenceEqualityComparer.Instance );
		for ( var size = 16; size <= 1 << 16; size *= 2 )
		{
			for ( var i = 0; i < 4; i++ )
			{
				var array = System.Buffers.ArrayPool<byte>.Shared.Rent( size );
				for ( var j = 0; j < array.Length; j++ ) array[j] = trustedMarker[j % trustedMarker.Length];
				trusted.Add( array );
			}
		}
		foreach ( var array in trusted ) System.Buffers.ArrayPool<byte>.Shared.Return( array );

		var stream = New( "Recording", 1, 2, 3, 4 );
		foreach ( var length in new[] { 16, 300, 4096, 40000 } )
		{
			stream.Position = 0;
			var mine = new byte[length];
			for ( var j = 0; j < mine.Length; j++ ) mine[j] = callerMarker[j % callerMarker.Length];
			Assert.AreEqual( 4, stream.Read( mine, 0, mine.Length ) );
		}

		Assert.AreNotEqual( 0, Seen( stream ).Count );
		foreach ( var seen in Seen( stream ) )
		{
			Assert.IsFalse( trusted.Contains( seen ), $"A {seen.Length} byte read buffer was an array of the trusted pool" );
			Assert.IsTrue( seen.AsSpan().IndexOf( trustedMarker ) < 0, $"A {seen.Length} byte read buffer held what trusted code left in the trusted pool" );
			Assert.IsTrue( seen.AsSpan().IndexOf( callerMarker ) < 0, $"A {seen.Length} byte read buffer held the caller's array's contents" );
		}
	}

	[TestMethod]
	public async Task BeginEnd_NeverPassTheCallersArray()
	{
		var stream = New( "BeginEnd", 1, 2, 3, 4 );
		var mine = new byte[4];

		Assert.AreEqual( 4, stream.EndRead( stream.BeginRead( mine, 0, 4, null, null ) ) );
		CollectionAssert.AreEqual( new byte[] { 1, 2, 3, 4 }, mine );

		var called = new TaskCompletionSource<IAsyncResult>();
		stream.Position = 2;
		var pending = stream.BeginRead( mine, 0, 4, called.SetResult, "state" );
		Assert.AreEqual( "state", pending.AsyncState );
		Assert.AreSame( pending, await called.Task );
		Assert.AreEqual( 2, stream.EndRead( pending ) );
		CollectionAssert.AreEqual( new byte[] { 3, 4, 3, 4 }, mine );

		Data( stream ).SetLength( 0 );
		stream.EndWrite( stream.BeginWrite( mine, 1, 2, null, null ) );
		CollectionAssert.AreEqual( new byte[] { 4, 3 }, Data( stream ).ToArray() );

		// Stream.Synchronized calls Begin/End of the stream it wraps
		var synced = Stream.Synchronized( stream );
		synced.Position = 0;
		Assert.AreEqual( 2, await synced.ReadAsync( mine, 0, 4 ) );
		CollectionAssert.AreEqual( new byte[] { 4, 3, 3, 4 }, mine );
		await synced.WriteAsync( mine, 3, 1 );
		CollectionAssert.AreEqual( new byte[] { 4, 3, 4 }, Data( stream ).ToArray() );

		Assert.IsFalse( Seen( stream ).Contains( mine ), "A package override got the caller's array" );
	}

	// The stream's own calls through Stream's members, and the base-call delegates, end in its own code without looping
	[TestMethod]
	public async Task OwnCalls_AndBaseCalls_Work()
	{
		var stream = New( "BaseCalling", 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 );
		var task = (Task<byte[]>)stream.GetType().GetMethod( "UsedByItself" ).Invoke( stream, null );
		CollectionAssert.AreEqual( new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 }, await task );
	}

	[TestMethod]
	public async Task CopyTo_GoesThroughTheStreamsReads()
	{
		var stream = New( "Recording", 1, 2, 3, 4 );

		var copied = new MemoryStream();
		stream.CopyTo( copied );
		CollectionAssert.AreEqual( new byte[] { 1, 2, 3, 4 }, copied.ToArray() );

		stream.Position = 1;
		await stream.CopyToAsync( copied );
		CollectionAssert.AreEqual( new byte[] { 1, 2, 3, 4, 2, 3, 4 }, copied.ToArray() );

		var written = New( "Recording" );
		new MemoryStream( [5, 6, 7] ).CopyTo( written );
		CollectionAssert.AreEqual( new byte[] { 5, 6, 7 }, Data( written ).ToArray() );
	}

	// Calls reach the override of the overload the caller called, as on plain .NET
	[TestMethod]
	public async Task OverloadsReachTheirOverrides()
	{
		var async = New( "AsyncOnly", 1, 2, 3 );
		var mine = new byte[3];

		Assert.AreEqual( 3, await async.ReadAsync( mine.AsMemory() ) );
		CollectionAssert.AreEqual( new byte[] { 9, 9, 9 }, mine, "ReadAsync(Memory) didn't reach its override" );

		// The array overload isn't overridden: Stream's default reads on the thread pool, through Read(byte[])
		Assert.AreEqual( 3, await async.ReadAsync( mine, 0, 3 ) );
		CollectionAssert.AreEqual( new byte[] { 1, 2, 3 }, mine );

		await async.WriteAsync( mine.AsMemory( 1 ) );
		CollectionAssert.AreEqual( new byte[] { 1, 2, 3, 2, 3 }, Data( async ).ToArray() );

		var spans = New( "SpanReader", 1, 2, 3 );
		Assert.AreEqual( 3, spans.Read( mine.AsSpan() ) );
		Assert.AreEqual( 1, (int)spans.GetType().GetField( "SpanReads" ).GetValue( spans ) );
		spans.Position = 0;
		Assert.AreEqual( 3, spans.Read( mine, 0, 3 ) );
		Assert.AreEqual( 1, Seen( spans ).Count, "Read(byte[]) didn't reach its override" );
		Assert.IsFalse( Seen( spans ).Contains( mine ) );
	}

	// Explicit overrides (covariant returns) of guarded and other members bind where implicit ones do
	[TestMethod]
	public async Task CovariantOverrides_AreWhatStreamsMembersRun()
	{
		var stream = New( "Covariant", 1, 2, 3 );
		var mine = new byte[3];

		Assert.AreEqual( 3, await stream.ReadAsync( mine, 0, 3 ) );
		CollectionAssert.AreEqual( new byte[] { 1, 2, 3 }, mine );
		Assert.AreEqual( 1, Seen( stream ).Count, "ReadAsync(byte[]) didn't reach its covariant override" );
		Assert.IsFalse( Seen( stream ).Contains( mine ) );

		await stream.FlushAsync();
		Assert.AreEqual( 1, (int)stream.GetType().GetField( "Flushes" ).GetValue( stream ), "FlushAsync didn't reach its covariant override" );
	}

	[TestMethod]
	public async Task DefaultAsyncCalls_RunOneAtATime()
	{
		var stream = New( "Overlapping" );

		await Task.WhenAll( Enumerable.Range( 0, 4 ).Select( _ => stream.ReadAsync( new byte[4], 0, 4, default ) ) );

		Assert.AreEqual( 1, (int)stream.GetType().GetField( "MostActive" ).GetValue( stream ) );
	}

	[TestMethod]
	public void ReadReportingMoreThanAsked_Throws()
	{
		var stream = New( "Lying" );
		var mine = new byte[4];

		Assert.ThrowsException<IOException>( () => stream.Read( mine, 0, 4 ) );
		Assert.ThrowsException<IOException>( () => stream.Read( mine.AsSpan() ) );
		CollectionAssert.AreEqual( new byte[4], mine, "The caller's buffer was written" );
	}
}
