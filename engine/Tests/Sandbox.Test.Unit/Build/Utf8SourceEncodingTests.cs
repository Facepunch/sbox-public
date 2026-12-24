using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Build;

[TestClass]
public class Utf8SourceEncodingTests
{
	[TestMethod]
	public void BomlessUtf8LiteralsCompileWithoutMojibake()
	{
		// This source file is BOM-less UTF-8; the em dash must compile to U+2014 rather than Windows-1252 "â€”".
		const string literal = "Total — 1 files";
		Assert.AreEqual( "Total \u2014 1 files", literal );
		Assert.IsFalse( literal.Contains( "\u00E2\u20AC\u201D", StringComparison.Ordinal ) );
	}

	[TestMethod]
	public void SandboxToolsCompilesBomlessUtf8OutputSummaryWithoutMojibake()
	{
		var assemblyPath = typeof( Editor.SceneCompileSession ).Assembly.Location;
		Assert.IsTrue( File.Exists( assemblyPath ), $"Assembly not found: {assemblyPath}" );

		using var stream = File.OpenRead( assemblyPath );
		using var pe = new PEReader( stream );
		var reader = pe.GetMetadataReader();

		var strings = new List<string>();
		for ( var handle = MetadataTokens.UserStringHandle( 1 ); !handle.IsNil; handle = reader.GetNextHandle( handle ) )
		{
			strings.Add( reader.GetUserString( handle ) );
		}

		Assert.IsTrue(
			strings.Any( s => s.Contains( "Total \u2014 ", StringComparison.Ordinal ) ),
			"Expected SceneCompileSession.OutputSummary to compile its BOM-less UTF-8 em dash as U+2014." );
		Assert.IsFalse(
			strings.Any( s => s.Contains( "Total \u00E2\u20AC\u201D ", StringComparison.Ordinal ) ),
			"Found Windows-1252 mojibake in compiled Sandbox.Tools.dll user strings." );
	}
}
