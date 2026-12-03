using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Sandbox.Internal;

// Addon code creating a StreamReader gets this one. Reads racing on one decoder can write past their destination,
// so each read holds the gate, and async reads run the gated sync ones since a derived StreamReader's async paths don't.
public class SafeStreamReader : StreamReader
{
	internal readonly ReaderGate Gate = new();

	public SafeStreamReader( Stream stream ) : base( stream ) { }
	public SafeStreamReader( Stream stream, bool detectEncodingFromByteOrderMarks ) : base( stream, detectEncodingFromByteOrderMarks ) { }
	public SafeStreamReader( Stream stream, Encoding encoding ) : base( stream, encoding ) { }
	public SafeStreamReader( Stream stream, Encoding encoding, bool detectEncodingFromByteOrderMarks ) : base( stream, encoding, detectEncodingFromByteOrderMarks ) { }
	public SafeStreamReader( Stream stream, Encoding encoding, bool detectEncodingFromByteOrderMarks, int bufferSize ) : base( stream, encoding, detectEncodingFromByteOrderMarks, bufferSize ) { }
	public SafeStreamReader( Stream stream, Encoding encoding = null, bool detectEncodingFromByteOrderMarks = true, int bufferSize = -1, bool leaveOpen = false ) : base( stream, encoding, detectEncodingFromByteOrderMarks, bufferSize, leaveOpen ) { }

	// EndOfStream fills the buffer and isn't virtual, addon reads of it are redirected here
	public static bool IsAtEnd( StreamReader reader )
	{
		if ( reader is not SafeStreamReader safe )
			return reader.EndOfStream;

		safe.Gate.Enter();
		try { return reader.EndOfStream; }
		finally { safe.Gate.Exit(); }
	}

	public override int Peek()
	{
		Gate.Enter();
		try { return base.Peek(); }
		finally { Gate.Exit(); }
	}

	public override int Read()
	{
		Gate.Enter();
		try { return base.Read(); }
		finally { Gate.Exit(); }
	}

	public override int Read( char[] buffer, int index, int count )
	{
		Gate.Enter();
		try { return base.Read( buffer, index, count ); }
		finally { Gate.Exit(); }
	}

	public override int Read( Span<char> buffer )
	{
		Gate.Enter();
		try { return base.Read( buffer ); }
		finally { Gate.Exit(); }
	}

	public override int ReadBlock( char[] buffer, int index, int count )
	{
		Gate.Enter();
		try { return base.ReadBlock( buffer, index, count ); }
		finally { Gate.Exit(); }
	}

	public override int ReadBlock( Span<char> buffer )
	{
		Gate.Enter();
		try { return base.ReadBlock( buffer ); }
		finally { Gate.Exit(); }
	}

	public override string ReadLine()
	{
		Gate.Enter();
		try { return base.ReadLine(); }
		finally { Gate.Exit(); }
	}

	public override string ReadToEnd()
	{
		Gate.Enter();
		try { return base.ReadToEnd(); }
		finally { Gate.Exit(); }
	}

	// Cancellation applies while waiting for the gate and before the read starts, a started read runs to the end
	public override Task<int> ReadAsync( char[] buffer, int index, int count ) => Gate.RunAsync( () => Read( buffer, index, count ), default );
	public override ValueTask<int> ReadAsync( Memory<char> buffer, CancellationToken cancellationToken = default ) => new( Gate.RunAsync( () => Read( buffer.Span ), cancellationToken ) );
	public override Task<int> ReadBlockAsync( char[] buffer, int index, int count ) => Gate.RunAsync( () => ReadBlock( buffer, index, count ), default );
	public override ValueTask<int> ReadBlockAsync( Memory<char> buffer, CancellationToken cancellationToken = default ) => new( Gate.RunAsync( () => ReadBlock( buffer.Span ), cancellationToken ) );
	public override Task<string> ReadLineAsync() => Gate.RunAsync( () => ReadLine(), default );
	public override ValueTask<string> ReadLineAsync( CancellationToken cancellationToken ) => new( Gate.RunAsync( () => ReadLine(), cancellationToken ) );
	public override Task<string> ReadToEndAsync() => Gate.RunAsync( () => ReadToEnd(), default );
	public override Task<string> ReadToEndAsync( CancellationToken cancellationToken ) => Gate.RunAsync( () => ReadToEnd(), cancellationToken );
}
