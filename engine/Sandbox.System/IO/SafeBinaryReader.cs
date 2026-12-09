using System;
using System.IO;
using System.Text;

namespace Sandbox.Internal;

// Addon code creating a BinaryReader gets this one. Char reads racing on one decoder can write past their destination.
public class SafeBinaryReader : BinaryReader
{
	internal readonly object Gate = new();

	public SafeBinaryReader( Stream input ) : base( input ) { }
	public SafeBinaryReader( Stream input, Encoding encoding ) : base( input, encoding ) { }
	public SafeBinaryReader( Stream input, Encoding encoding, bool leaveOpen ) : base( input, encoding, leaveOpen ) { }

	public override int PeekChar() { lock ( Gate ) return base.PeekChar(); }
	public override int Read() { lock ( Gate ) return base.Read(); }
	public override int Read( char[] buffer, int index, int count ) { lock ( Gate ) return base.Read( buffer, index, count ); }
	public override int Read( Span<char> buffer ) { lock ( Gate ) return base.Read( buffer ); }
	public override char ReadChar() { lock ( Gate ) return base.ReadChar(); }
	public override char[] ReadChars( int count ) { lock ( Gate ) return base.ReadChars( count ); }
	public override string ReadString() { lock ( Gate ) return base.ReadString(); }
}
