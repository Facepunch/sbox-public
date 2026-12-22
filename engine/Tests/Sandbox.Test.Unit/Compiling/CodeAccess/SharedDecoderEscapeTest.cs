using System.Linq;

namespace CompilingTests.CodeAccess;

// The runtime keeps calls racing on one codec or reader in bounds, so packages get the real ones.
// What stays denied is denied for reasons of its own.
[TestClass]
[DoNotParallelize]
public class SharedDecoderEscapeTest
{
	static CodeAccessGate.Result Verify( string source, bool runGenerator )
	{
		var result = CodeAccessGate.Verify( source, runGenerator: runGenerator );
		Assert.IsFalse( result.EmitFailed, $"fixture must be valid C#: {result}" );
		return result;
	}

	static void AssertDenied( string source, string expected, bool runGenerator )
	{
		var result = Verify( source, runGenerator );
		Assert.IsTrue( result.Denied.Any( x => x.Contains( expected ) ), $"Expected an access error for '{expected}': {result}" );
	}

	[DataTestMethod]
	// Opens a file
	[DataRow( "public static class P { public static object M( string path ) => new System.IO.StreamReader( path ); }", "System.IO.StreamReader..ctor", false )]
	[DataRow( "public static class P { public static object M( string path ) => new System.IO.StreamReader( path ); }", "System.IO.StreamReader..ctor", true )]
	// Reads racing on one transcoding stream can copy out bytes of its uninitialised read buffer
	[DataRow( "public static class P { public static object M( System.IO.Stream s ) => System.Text.Encoding.CreateTranscodingStream( s, System.Text.Encoding.Unicode, System.Text.Encoding.UTF8 ); }", "System.Text.Encoding.CreateTranscodingStream", true )]
	[DataRow( "public static class P { public static object M( System.Net.Http.HttpContent c ) => System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsAsyncEnumerable<int>( c ); }", "ReadFromJsonAsAsyncEnumerable", true )]
	public void Form_Is_Rejected( string source, string expected, bool runGenerator ) => AssertDenied( source, expected, runGenerator );

	[DataTestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void RealReadersAndCodecs_Are_Allowed( bool runGenerator )
	{
		const string source = """
			using System;
			using System.IO;
			using System.Text;
			using Reader = System.IO.StreamReader;

			public class Holder
			{
				public StreamReader Reader;
				public Encoding Encoding;
			}

			public static class P
			{
				public static string M( Stream stream, Encoding maybe, StreamReader maybeReader, Holder holder )
				{
					StreamReader reader = new StreamReader( stream );
					StreamReader implicitReader = new( stream, Encoding.Unicode, true, 1024, true );
					var aliased = new Reader( stream );
					using var binary = new BinaryReader( stream, Encoding.UTF8, true );
					Decoder decoder = Encoding.Unicode.GetDecoder();
					var chars = new char[4];
					decoder.GetChars( new byte[] { 104, 0 }, 0, 2, chars, 0 );
					decoder.Fallback = DecoderFallback.ExceptionFallback;
					decoder.FallbackBuffer.Reset();
					Encoder encoder = new UTF32Encoding().GetEncoder();
					encoder.GetBytes( chars, 0, 1, new byte[8], 0, true );
					encoder.Fallback = EncoderFallback.ReplacementFallback;
					var remaining = encoder.FallbackBuffer.Remaining;
					Decoder maybeDecoder = maybe?.GetDecoder();
					Decoder chained = holder?.Encoding.GetDecoder();
					Func<Decoder> factory = maybe.GetDecoder;
					bool? maybeEnd = maybeReader?.EndOfStream;
					var atEnd = reader is { EndOfStream: true };
					return reader.EndOfStream ? binary.ReadString() : implicitReader.ReadToEnd() + aliased.ReadLine() + remaining;
				}
			}
			""";

		var result = Verify( source, runGenerator );

		Assert.AreEqual( 0, result.Denied.Count, $"Real readers and codecs must pass: {result}" );
	}
}
