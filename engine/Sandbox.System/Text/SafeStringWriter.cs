using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Sandbox.Internal;

// Addon code naming StringWriter is redirected here, the real one appends without a lock.
public sealed class SafeStringWriter : TextWriter
{
	private static readonly UnicodeEncoding s_encoding = new( bigEndian: false, byteOrderMark: false );

	private readonly SafeStringBuilder _sb;

	public SafeStringWriter() : this( new SafeStringBuilder(), CultureInfo.CurrentCulture ) { }
	public SafeStringWriter( IFormatProvider formatProvider ) : this( new SafeStringBuilder(), formatProvider ) { }
	public SafeStringWriter( SafeStringBuilder sb ) : this( sb, CultureInfo.CurrentCulture ) { }

	public SafeStringWriter( SafeStringBuilder sb, IFormatProvider formatProvider ) : base( formatProvider )
	{
		_sb = sb ?? throw new ArgumentNullException( nameof( sb ) );
	}

	public override Encoding Encoding => s_encoding;

	public SafeStringBuilder GetStringBuilder() => _sb;

	public override void Write( char value ) => _sb.Append( value );
	public override void Write( char[] buffer, int index, int count ) => _sb.Append( buffer, index, count );
	public override void Write( ReadOnlySpan<char> buffer ) => _sb.Append( buffer );
	public override void Write( string value ) => _sb.Append( value );

	public override void WriteLine( ReadOnlySpan<char> buffer )
	{
		Write( buffer );
		WriteLine();
	}

	public override Task WriteAsync( char value ) { Write( value ); return Task.CompletedTask; }
	public override Task WriteAsync( string value ) { Write( value ); return Task.CompletedTask; }
	public override Task WriteAsync( char[] buffer, int index, int count ) { Write( buffer, index, count ); return Task.CompletedTask; }
	public override Task WriteAsync( ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default ) { Write( buffer.Span ); return Task.CompletedTask; }
	public override Task WriteLineAsync( char value ) { WriteLine( value ); return Task.CompletedTask; }
	public override Task WriteLineAsync( string value ) { WriteLine( value ); return Task.CompletedTask; }
	public override Task WriteLineAsync( char[] buffer, int index, int count ) { WriteLine( buffer, index, count ); return Task.CompletedTask; }
	public override Task WriteLineAsync( ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default ) { WriteLine( buffer.Span ); return Task.CompletedTask; }
	public override Task FlushAsync() => Task.CompletedTask;

	public override string ToString() => _sb.ToString();
}
