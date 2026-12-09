using System.Linq;

namespace CompilingTests.CodeAccess;

// Calls racing on one codec share its fallback buffer, so packages only get locked readers and codecs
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
	[DataRow( "public static class P { public static object M( System.IO.Stream s ) => new System.IO.StreamReader( s ); }", "System.IO.StreamReader..ctor" )]
	[DataRow( "public static class P { public static object M( System.IO.Stream s ) => new System.IO.BinaryReader( s, System.Text.Encoding.Unicode ); }", "System.IO.BinaryReader..ctor" )]
	[DataRow( "public static class P { public static bool M( System.IO.StreamReader r ) => r.EndOfStream; }", "System.IO.StreamReader.get_EndOfStream" )]
	[DataRow( "public static class P { public static object M() => System.Text.Encoding.Unicode.GetDecoder(); }", "GetDecoder" )]
	[DataRow( "public static class P { public static object M() => new System.Text.UTF32Encoding().GetDecoder(); }", "GetDecoder" )]
	[DataRow( "public static class P { public static object M() => System.Text.Encoding.Unicode.GetEncoder(); }", "GetEncoder" )]
	[DataRow( "public static class P { public static object M() => new System.Text.UTF32Encoding().GetEncoder(); }", "GetEncoder" )]
	public void RawForm_Is_Rejected( string source, string expected ) => AssertDenied( source, expected, runGenerator: false );

	// Denied with the generator on too: what the rewrite leaves alone, and what has no safe form
	[DataTestMethod]
	[DataRow( "public static class P { public static object M( string path ) => new System.IO.StreamReader( path ); }", "System.IO.StreamReader..ctor" )]
	[DataRow( "public static class P { public static bool M( System.IO.StreamReader r ) => r is { EndOfStream: true }; }", "System.IO.StreamReader.get_EndOfStream" )]
	[DataRow( "public static class P { public static object M( System.IO.Stream s ) => System.Text.Encoding.CreateTranscodingStream( s, System.Text.Encoding.Unicode, System.Text.Encoding.UTF8 ); }", "System.Text.Encoding.CreateTranscodingStream" )]
	[DataRow( "public static class P { public static void M( System.Text.Decoder d ) => d.Fallback = System.Text.DecoderFallback.ReplacementFallback; }", "System.Text.Decoder.set_Fallback" )]
	[DataRow( "public static class P { public static void M( System.Text.Encoder e ) => e.Fallback = System.Text.EncoderFallback.ReplacementFallback; }", "System.Text.Encoder.set_Fallback" )]
	[DataRow( "public static class P { public static object M( System.Text.Decoder d ) => d.FallbackBuffer; }", "System.Text.Decoder.get_FallbackBuffer" )]
	[DataRow( "public static class P { public static object M( System.Text.Encoder e ) => e.FallbackBuffer; }", "System.Text.Encoder.get_FallbackBuffer" )]
	[DataRow( "public static class P { public static object M( System.Net.Http.HttpContent c ) => System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsAsyncEnumerable<int>( c ); }", "ReadFromJsonAsAsyncEnumerable" )]
	public void UnrewrittenForm_Is_Rejected( string source, string expected ) => AssertDenied( source, expected, runGenerator: true );

	[TestMethod]
	public void RewrittenForms_Are_Allowed()
	{
		const string source = """
			using System;
			using System.IO;
			using System.Text;
			using Reader = System.IO.StreamReader;

			public class OwnReader : StreamReader
			{
				public OwnReader( Stream s ) : base( s, Encoding.Unicode ) { }
				public override string ReadLine() => base.ReadLine()?.Trim();
				public bool AtEnd => EndOfStream;
				public bool BaseAtEnd => base.EndOfStream;
			}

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
					Encoder encoder = Encoding.Unicode.GetEncoder();
					encoder.GetBytes( chars, 0, 1, new byte[8], 0, true );
					Decoder maybeDecoder = maybe?.GetDecoder();
					Encoder maybeEncoder = maybe?.GetEncoder();
					Decoder chained = holder?.Encoding.GetDecoder();
					Func<Decoder> factory = maybe.GetDecoder;
					bool? maybeEnd = maybeReader?.EndOfStream;
					bool? chainedEnd = holder?.Reader.EndOfStream;
					var own = new OwnReader( stream );
					var name = nameof( maybeReader.EndOfStream );
					var reassigned = new StreamReader( stream );
					reassigned = maybeReader;
					var passed = new BinaryReader( stream );
					Take( ref reassigned, ref passed );
					System.Threading.Tasks.Task<StreamReader> task = System.Threading.Tasks.Task.FromResult( new StreamReader( stream ) );
					return reader.EndOfStream && own.AtEnd && own.BaseAtEnd ? own.ReadLine() + name : implicitReader.ReadToEnd() + binary.ReadString() + aliased.ReadLine();
				}

				static void Take( ref StreamReader reader, ref BinaryReader binary ) { }
			}
			""";

		var result = Verify( source, runGenerator: true );

		Assert.AreEqual( 0, result.Denied.Count, $"Rewritten readers and codecs must pass: {result}" );
	}
}
