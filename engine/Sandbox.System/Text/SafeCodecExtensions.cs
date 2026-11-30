using System.ComponentModel;
using System.IO;
using System.Text;
using Sandbox.Internal;

// Addon calls to Encoding.GetDecoder, Encoding.GetEncoder and StreamReader.EndOfStream are renamed to these, so the raw codec
// never reaches addon code. Extensions in the global namespace keep ?. chains and method groups working without a using.
[EditorBrowsable( EditorBrowsableState.Never )]
public static class SafeCodecExtensions
{
	public static Decoder SafeGetDecoder( this Encoding encoding ) => new SafeDecoder( encoding.GetDecoder() );
	public static Encoder SafeGetEncoder( this Encoding encoding ) => new SafeEncoder( encoding.GetEncoder() );
	public static bool SafeIsAtEnd( this StreamReader reader ) => SafeStreamReader.IsAtEnd( reader );
}
