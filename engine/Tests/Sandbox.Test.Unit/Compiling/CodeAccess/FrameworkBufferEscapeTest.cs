using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox;

namespace CompilingTests.CodeAccess;

// The framework rents from the process wide ArrayPool and passes the array to overrides of these
// types, so a package override could keep it after it goes back to the pool. Encodings and hash
// algorithms can't be derived from, streams and text classes can't override the overloads that get one.
[TestClass]
[DoNotParallelize]
public class FrameworkBufferEscapeTest
{
	static CodeAccessGate.Result Verify( string source, bool runGenerator = true )
	{
		var result = CodeAccessGate.Verify( source, runGenerator: runGenerator );
		Assert.IsFalse( result.EmitFailed, $"fixture must be valid C#: {result}" );
		return result;
	}

	const string StreamMembers = """
		public override bool CanRead => true;
		public override bool CanSeek => false;
		public override bool CanWrite => true;
		public override long Length => 0;
		public override long Position { get => 0; set { } }
		public override void Flush() { }
		public override int Read( byte[] buffer, int offset, int count ) => 0;
		public override long Seek( long offset, System.IO.SeekOrigin origin ) => 0;
		public override void SetLength( long value ) { }
		public override void Write( byte[] buffer, int offset, int count ) { }
		""";

	[DataTestMethod]
	[DataRow( "public class P : System.Text.UTF8Encoding { public override int GetBytes( char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex ) => 0; }", "System.Text.Encoding" )]
	[DataRow( "public class P : System.Text.Encoder { public override int GetByteCount( char[] chars, int index, int count, bool flush ) => 0; public override int GetBytes( char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex, bool flush ) => 0; }", "System.Text.Encoder" )]
	[DataRow( "public class P : System.Text.Decoder { public override int GetCharCount( byte[] bytes, int index, int count ) => 0; public override int GetChars( byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex ) => 0; }", "System.Text.Decoder" )]
	[DataRow( "public class P : System.Security.Cryptography.HashAlgorithm { protected override void HashCore( byte[] array, int ibStart, int cbSize ) { } protected override byte[] HashFinal() => null; public override void Initialize() { } }", "System.Security.Cryptography.HashAlgorithm" )]
	[DataRow( "public class P : System.Security.Cryptography.SHA256 { protected override void HashCore( byte[] array, int ibStart, int cbSize ) { } protected override byte[] HashFinal() => null; public override void Initialize() { } }", "System.Security.Cryptography.HashAlgorithm" )]
	public void DerivingABufferPassingBase_Is_Rejected( string source, string expected )
	{
		var result = Verify( source );

		Assert.IsTrue( result.Denied.Any( x => x.Contains( $"'{expected} as a base class'" ) ), $"Expected {expected} to be refused as a base: {result}" );
	}

	[DataTestMethod]
	[DataRow( "public class P : System.IO.MemoryStream { public override int Read( byte[] buffer, int offset, int count ) => 0; }", "System.IO.Stream.Read( System.Byte[], System.Int32, System.Int32 )" )]
	[DataRow( "public class A : System.IO.MemoryStream { } public class P : A { public override void Write( byte[] buffer, int offset, int count ) { } }", "System.IO.Stream.Write( System.Byte[], System.Int32, System.Int32 )" )]
	[DataRow( "public class P( System.IO.Stream s ) : System.IO.Compression.GZipStream( s, System.IO.Compression.CompressionMode.Compress ) { public override int Read( System.Span<byte> buffer ) => 0; }", "System.IO.Stream.Read( System.Span`1<System.Byte> )" )]
	[DataRow( "public class P : System.IO.TextWriter { public override System.Text.Encoding Encoding => null; public override void Write( char[] buffer, int index, int count ) { } }", "System.IO.TextWriter.Write( System.Char[], System.Int32, System.Int32 )" )]
	[DataRow( "public class P : System.IO.TextReader { public override int Read( char[] buffer, int index, int count ) => 0; }", "System.IO.TextReader.Read( System.Char[], System.Int32, System.Int32 )" )]
	[DataRow( "public class P( System.IO.Stream s ) : System.IO.StreamReader( s ) { public override int Read( char[] buffer, int index, int count ) => 0; }", "System.IO.TextReader.Read( System.Char[], System.Int32, System.Int32 )" )]
	[DataRow( "public class P : System.IO.BinaryWriter { public override void Write( byte[] buffer, int index, int count ) { } }", "System.IO.BinaryWriter.Write( System.Byte[], System.Int32, System.Int32 )" )]
	public void OverridingABufferOverload_Is_Rejected( string source, string expected )
	{
		var result = Verify( source );

		Assert.IsTrue( result.Denied.Any( x => x.Contains( $"'{expected} as an override" ) ), $"Expected the {expected} override to be refused: {result}" );
	}

	// A Stream the generator didn't rewrite to SafeStream has to override the abstract array overloads
	[TestMethod]
	public void RawStreamSubclass_Is_Rejected()
	{
		var result = Verify( "public class P : System.IO.Stream { " + StreamMembers + " }", runGenerator: false );

		Assert.IsTrue( result.Denied.Any( x => x.Contains( "System.IO.Stream.Read( System.Byte[], System.Int32, System.Int32 ) as an override" ) ), $"Expected the Read override to be refused: {result}" );
		Assert.IsTrue( result.Denied.Any( x => x.Contains( "System.IO.Stream.Write( System.Byte[], System.Int32, System.Int32 ) as an override" ) ), $"Expected the Write override to be refused: {result}" );
	}

	// Overrides every listed overload, so an entry that stopped naming a real virtual method fails here
	[TestMethod]
	public void EveryNoOverrideEntry_Is_Rejected()
	{
		var compilation = CSharpCompilation.Create( "probe", references: CodeAccessGate.BuildReferences() );
		var format = SymbolDisplayFormat.FullyQualifiedFormat;

		string Overrides( string type ) => string.Join( " ", compilation.GetTypeByMetadataName( type ).GetMembers().OfType<IMethodSymbol>()
			.Where( x => Rules.NoOverride.Contains( SymbolSignature.Method( x ) ) )
			.Select( x => $"public override {x.ReturnType.ToDisplayString( format )} {x.Name}( {string.Join( ", ", x.Parameters.Select( p => $"{p.Type.ToDisplayString( format )} {p.Name}" ) )} ) => throw null;" ) );

		var result = Verify( $$"""
			public class S : System.IO.MemoryStream { {{Overrides( "System.IO.Stream" )}} }
			public class W : System.IO.TextWriter { public override System.Text.Encoding Encoding => null; {{Overrides( "System.IO.TextWriter" )}} }
			public class R : System.IO.TextReader { {{Overrides( "System.IO.TextReader" )}} }
			public class B : System.IO.BinaryWriter { {{Overrides( "System.IO.BinaryWriter" )}} }
			""" );

		foreach ( var entry in Rules.NoOverride )
			Assert.IsTrue( result.Denied.Any( x => x.Contains( $"'{entry} as an override" ) ), $"Expected the {entry} override to be refused: {result}" );
	}

	// Encoding.GetEncoding asks registered providers first, so one would stand in for every caller in the process
	[TestMethod]
	public void RegisteringAnEncodingProvider_Is_Rejected()
	{
		var result = Verify( "public static class P { public static void M( System.Text.EncodingProvider provider ) => System.Text.Encoding.RegisterProvider( provider ); }" );

		Assert.IsTrue( result.Denied.Any( x => x.Contains( "System.Text.Encoding.RegisterProvider" ) ), $"Expected a RegisterProvider access error: {result}" );
		Assert.IsTrue( result.Denied.Any( x => x.Contains( "System.Text.EncodingProvider'" ) ), $"Expected an EncodingProvider access error: {result}" );
	}

	// HttpContent isn't on the list: every override it hands a stream to needs this parameter type
	[TestMethod]
	public void HttpContentSerializeOverride_Is_Rejected()
	{
		var result = Verify( "public class P( string s ) : System.Net.Http.StringContent( s ) { protected override System.Threading.Tasks.Task SerializeToStreamAsync( System.IO.Stream stream, System.Net.TransportContext context ) => null; }" );

		Assert.IsTrue( result.Denied.Any( x => x.Contains( "System.Net.TransportContext" ) ), $"Expected a TransportContext access error: {result}" );
	}

	[DataTestMethod]
	[DataRow( "public static class P { public static long M( System.IO.Stream s ) { using var m = new System.IO.MemoryStream(); s.CopyTo( m ); return m.Length; } }" )]
	[DataRow( "public static class P { public static byte[] M() { using var m = new System.IO.MemoryStream(); using var w = new System.IO.BinaryWriter( m ); w.Write( 1 ); return m.ToArray(); } }" )]
	[DataRow( "public static class P { public static byte[] M( string s ) => System.Text.Encoding.UTF8.GetBytes( s ); }" )]
	[DataRow( "public static class P { public static void M( System.IO.TextWriter w ) => w.Write( 1 ); }" )]
	[DataRow( "public class P<T> where T : System.IO.Stream { public T Value; }" )]
	[DataRow( "public class A { } public class P : A { }" )]
	[DataRow( "public class P : System.Collections.Generic.List<int> { }" )]
	[DataRow( "public class P : System.Exception { }" )]
	[DataRow( "public class P( System.IO.Stream s ) : System.IO.BinaryWriter( s ) { public void WriteTwice( int x ) { Write( x ); Write( x ); } public override void Write( int x ) => base.Write( x + 1 ); }" )]
	[DataRow( "public class P( string s ) : System.Net.Http.StringContent( s ) { }" )]
	[DataRow( "public class P( System.IO.Stream s ) : System.IO.Compression.GZipStream( s, System.IO.Compression.CompressionMode.Compress ) { }" )]
	[DataRow( "public class P : System.IO.MemoryStream { public override void Write( System.ReadOnlySpan<byte> buffer ) { } public override void WriteByte( byte value ) { } public override int ReadByte() => -1; public override void Flush() { } }" )]
	[DataRow( "public class P : System.IO.TextWriter { public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8; public override void Write( char value ) { } public override void Write( string value ) { } public override void Write( System.ReadOnlySpan<char> buffer ) { } public override void WriteLine( string value ) { } }" )]
	[DataRow( "public class P : System.IO.TextReader { public override int Peek() => -1; public override int Read() => -1; public override string ReadLine() => null; public override string ReadToEnd() => null; }" )]
	[DataRow( "public class P( System.IO.Stream s ) : System.IO.StreamReader( s ) { public override int Read() => -1; }" )]
	[DataRow( "public static class P { public static byte[] M( byte[] b ) { using var sha = System.Security.Cryptography.SHA256.Create(); return sha.ComputeHash( b ); } }" )]
	public void UsingThoseTypes_Is_Allowed( string source )
	{
		var result = Verify( source );

		Assert.AreEqual( 0, result.Denied.Count, $"Control must pass: {result}" );
	}
}
