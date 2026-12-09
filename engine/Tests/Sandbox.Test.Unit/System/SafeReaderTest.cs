using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Sandbox.Internal;

namespace SystemTests;

[TestClass]
public class SafeReaderTest
{
	static MemoryStream Utf16WithBom( string text ) => new( [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes( text )] );

	[TestMethod]
	public async Task StreamReaderStillDetectsByteOrderMarks()
	{
		using var reader = new SafeStreamReader( Utf16WithBom( "first\nsecond" ) );

		Assert.AreEqual( "first", reader.ReadLine() );
		Assert.AreEqual( Encoding.Unicode.WebName, reader.CurrentEncoding.WebName );
		Assert.IsFalse( reader.SafeIsAtEnd() );
		Assert.AreEqual( "second", await reader.ReadLineAsync() );
		Assert.IsTrue( reader.SafeIsAtEnd() );
	}

	[TestMethod]
	public async Task StreamReaderAsyncReadsReturnTheText()
	{
		using var reader = new SafeStreamReader( Utf16WithBom( "hello world" ) );
		var buffer = new char[5];

		Assert.AreEqual( 5, await reader.ReadBlockAsync( buffer.AsMemory() ) );
		Assert.AreEqual( "hello", new string( buffer ) );
		Assert.AreEqual( " world", await reader.ReadToEndAsync() );
	}

	[TestMethod]
	public void BinaryReaderReadsStringsAndChars()
	{
		var data = new MemoryStream();
		using ( var writer = new BinaryWriter( data, Encoding.Unicode, true ) )
		{
			writer.Write( "text" );
			writer.Write( 'x' );
			writer.Write( "ab".ToCharArray() );
		}

		data.Position = 0;
		using var reader = new SafeBinaryReader( data, Encoding.Unicode );

		Assert.AreEqual( "text", reader.ReadString() );
		Assert.AreEqual( 'x', reader.ReadChar() );
		CollectionAssert.AreEqual( "ab".ToCharArray(), reader.ReadChars( 2 ) );
	}

	[TestMethod]
	public void DecoderKeepsStateAcrossCalls()
	{
		var decoder = Encoding.Unicode.SafeGetDecoder();
		var chars = new char[2];
		var bytes = Encoding.Unicode.GetBytes( "hi" );

		var first = decoder.GetChars( bytes, 0, 3, chars, 0 );
		var second = decoder.GetChars( bytes, 3, 1, chars, first );

		Assert.AreEqual( 2, first + second );
		Assert.AreEqual( "hi", new string( chars ) );
	}

	[TestMethod]
	public void EncoderKeepsStateAcrossCalls()
	{
		var encoder = Encoding.UTF8.SafeGetEncoder();
		var bytes = new byte[8];
		var text = "\U0001F600";

		var first = encoder.GetBytes( text.ToCharArray(), 0, 1, bytes, 0, false );
		var second = encoder.GetBytes( text.ToCharArray(), 1, 1, bytes, first, true );

		Assert.AreEqual( text, Encoding.UTF8.GetString( bytes, 0, first + second ) );
	}

	// The test thread holds the gate, a read on another thread has to block on it
	static void AssertReadWaitsForTheGate( Action hold, Action release, Action read )
	{
		hold();
		using var done = new ManualResetEventSlim();
		var worker = new Thread( () => { read(); done.Set(); } );

		try
		{
			worker.Start();
			Assert.IsTrue( SpinWait.SpinUntil( () => done.IsSet || worker.ThreadState.HasFlag( ThreadState.WaitSleepJoin ), 5000 ), "The read never blocked" );
			Assert.IsFalse( done.IsSet, "The read ran without taking the gate" );
		}
		finally
		{
			release();
		}

		Assert.IsTrue( done.Wait( 5000 ), "The read never finished after the gate was released" );
	}

	static void AssertReadWaitsForTheGate( object gate, Action read ) => AssertReadWaitsForTheGate( () => Monitor.Enter( gate ), () => Monitor.Exit( gate ), read );

	[TestMethod]
	public void ReadsTakeTheirGate()
	{
		using var streamReader = new SafeStreamReader( Utf16WithBom( "a\nb\nc" ) );
		AssertReadWaitsForTheGate( streamReader.Gate.Enter, streamReader.Gate.Exit, () => streamReader.ReadLine() );
		AssertReadWaitsForTheGate( streamReader.Gate.Enter, streamReader.Gate.Exit, () => streamReader.SafeIsAtEnd() );
		AssertReadWaitsForTheGate( streamReader.Gate.Enter, streamReader.Gate.Exit, () => streamReader.ReadLineAsync().Wait() );

		var data = new MemoryStream();
		using ( var writer = new BinaryWriter( data, Encoding.Unicode, true ) ) writer.Write( "text" );
		data.Position = 0;
		using var binaryReader = new SafeBinaryReader( data, Encoding.Unicode );
		AssertReadWaitsForTheGate( binaryReader.Gate, () => binaryReader.ReadString() );

		var decoder = (SafeDecoder)Encoding.Unicode.SafeGetDecoder();
		AssertReadWaitsForTheGate( decoder.Gate, () => decoder.GetChars( new byte[] { 104, 0 }, 0, 2, new char[1], 0 ) );

		var encoder = (SafeEncoder)Encoding.Unicode.SafeGetEncoder();
		AssertReadWaitsForTheGate( encoder.Gate, () => encoder.GetBytes( "h".ToCharArray(), 0, 1, new byte[2], 0, true ) );
	}

	// A locked read calling another through base runs on the thread that holds the gate
	[TestMethod]
	public void GatedReadsReenterOnTheirThread()
	{
		using var reader = new SafeStreamReader( Utf16WithBom( "hello" ) );
		Span<char> buffer = stackalloc char[5];

		Assert.AreEqual( 5, reader.ReadBlock( buffer ) );
		Assert.AreEqual( "hello", buffer.ToString() );
	}

	[TestMethod]
	public async Task AsyncReadWaitingForTheGateCanBeCancelled()
	{
		using var reader = new SafeStreamReader( Utf16WithBom( "a\nb" ) );
		using var cancel = new CancellationTokenSource();

		reader.Gate.Enter();
		try
		{
			var pending = reader.ReadLineAsync( cancel.Token ).AsTask();
			cancel.Cancel();
			var cancelled = false;
			try { await pending; }
			catch ( OperationCanceledException ) { cancelled = true; }
			Assert.IsTrue( cancelled, "The read waiting for the gate wasn't cancelled" );
		}
		finally
		{
			reader.Gate.Exit();
		}

		Assert.AreEqual( "a", reader.ReadLine() );
	}

	[TestMethod]
	public void DisposeDoesNotWaitForAPendingRead()
	{
		using var reader = new SafeStreamReader( Utf16WithBom( "a" ) );

		reader.Gate.Enter();
		try
		{
			_ = reader.ReadLineAsync();
			Assert.IsTrue( Task.Run( reader.Dispose ).Wait( 5000 ), "Dispose waited for the gate" );
		}
		finally
		{
			reader.Gate.Exit();
		}
	}
}
