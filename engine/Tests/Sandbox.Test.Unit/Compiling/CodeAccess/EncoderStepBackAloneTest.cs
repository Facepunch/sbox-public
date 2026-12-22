using System;
using System.IO;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Internal;

namespace CompilingTests.CodeAccess;

// An encoder holding a leftover high surrogate and unwritten fallback chars at once steps back over a char it never
// read before falling back the high surrogate. That needs no race: package code gets there on one thread by leaving a
// high surrogate with Convert and then filling the fallback buffer through Encoder.FallbackBuffer. On a stock runtime
// the step lands before the input, and the char found there is read and encoded. The '~' in front of the input is
// what it reads.
[TestClass]
[DoNotParallelize]
public class EncoderStepBackAloneTest
{
	const string Source = """
		using System;
		using System.Text;

		public static class Probe
		{
			public static string Run( string name, string replacement )
			{
				var encoding = Encoding.GetEncoding( name, new EncoderReplacementFallback( replacement ), DecoderFallback.ReplacementFallback );
				var encoder = encoding.GetEncoder();
				var bytes = new byte[64];

				// Leaves a high surrogate in the encoder
				encoder.Convert( "\uD800".AsSpan(), bytes, false, out _, out _, out _ );

				// Leaves fallback chars in its buffer
				encoder.FallbackBuffer.Fallback( 'a', 0 );

				var chars = new[] { '~', '+', 'b' };
				Array.Clear( bytes );
				encoder.Convert( chars.AsSpan( 1 ), bytes, true, out int charsUsed, out int bytesUsed, out _ );
				return charsUsed + "|" + encoding.GetString( bytes, 0, bytesUsed );
			}
		}
		""";

	static LoadContext context;
	static Type probe;

	[ClassInitialize]
	public static void ClassInitialize( TestContext _ )
	{
		var gate = CodeAccessGate.Verify( Source );
		Assert.IsFalse( gate.EmitFailed, gate.ToString() );
		Assert.AreEqual( 0, gate.Denied.Count, $"The probe must pass the access check: {gate}" );

		var options = new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary ).WithOptimizationLevel( OptimizationLevel.Release );
		var compilation = CSharpCompilation.Create( "package.encoderstepback", [CSharpSyntaxTree.ParseText( Source )], CodeAccessGate.BuildReferences(), options );

		using var stream = new MemoryStream();
		var emit = compilation.Emit( stream );
		Assert.IsTrue( emit.Success, string.Join( "\n", emit.Diagnostics ) );

		context = new LoadContext();
		probe = context.LoadWithEmbeds( stream.ToArray() ).GetType( "Probe" );
	}

	[ClassCleanup]
	public static void ClassCleanup()
	{
		context?.UnloadChildren();
		context?.Unload();
	}

	[DataTestMethod]
	[DataRow( "utf-16", "?" )]
	[DataRow( "utf-16BE", "?" )]
	[DataRow( "utf-32", "?" )]
	[DataRow( "utf-32BE", "?" )]
	[DataRow( "utf-16", "😀" )]
	[DataRow( "utf-32", "😀" )]
	public void LeftoverAndFallbackData_StayInTheInput( string name, string replacement )
	{
		string result;
		try { result = (string)probe.GetMethod( "Run" ).Invoke( null, [name, replacement] ); }
		catch ( System.Reflection.TargetInvocationException e ) when ( e.InnerException is ArgumentException ) { return; } // throwing is fine

		var parts = result.Split( '|', 2 );
		Assert.IsTrue( int.Parse( parts[0] ) >= 0, $"{name}: charsUsed {parts[0]} points before the input" );
		Assert.IsFalse( parts[1].Contains( '~' ), $"{name}: the encoder read the char before its input: {parts[1]}" );
	}
}
