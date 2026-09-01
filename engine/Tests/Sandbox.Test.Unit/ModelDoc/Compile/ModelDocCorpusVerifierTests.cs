using Sandbox.ModelDoc.Compile;
using Sandbox.ModelDoc.Document;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ModelDocCompileTests;

[TestClass]
public class ModelDocCorpusVerifierTests
{
	private const string Header = "<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:modeldoc30:version{8c2d7a91-9c42-4bf0-883a-5a3b1762d4f1} -->";

	[TestMethod]
	public void VerifiesCurrentFormatWholeResourceBytes()
	{
		using var directory = new TemporaryDirectory();
		var source = ModelDocDocument.Parse( $$"""
			{{Header}}
			{
				rootNode =
					{
						_class = "RootNode"
					}
			}
			""" ).Serialize();
		var sourcePath = Path.Combine( directory.Path, "test.vmdl" );
		File.WriteAllText( sourcePath, source );
		var compilePaths = new List<string>();

		var result = ModelDocCorpusVerifier.VerifyDirectory( directory.Path,
			( path, source ) =>
			{
				compilePaths.Add( path );
				return ModelDocCompileArtifact.FromBytes( Resource( Encoding.UTF8.GetBytes( source ) ) );
			} );

		Assert.IsTrue( result.Success );
		Assert.AreEqual( 1, result.ModelDocs );
		Assert.AreEqual( 1, result.CurrentFormatCompared );
		Assert.AreEqual( 0, result.UpgradedCompared );
		Assert.AreEqual( 2, compilePaths.Count );
		Assert.IsTrue( compilePaths.TrueForAll( path => path == sourcePath ) );
	}

	[TestMethod]
	public void ReportsCompiledDataDifferences()
	{
		using var directory = new TemporaryDirectory();
		File.WriteAllText( Path.Combine( directory.Path, "test.vmdl" ), $$"""
			{{Header}}
			{
				rootNode =
					{
						_class = "RootNode"
					}
			}
			""" );
		File.WriteAllText( Path.Combine( directory.Path, "broken.vmdl" ), """
			<!-- KV3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} FORMAT : MODELdoc30 : version{8c2d7a91-9c42-4bf0-883a-5a3b1762d4f1} -->
			{
			""" );
		var compileCount = 0;

		var result = ModelDocCorpusVerifier.VerifyDirectory( directory.Path,
			( _, _ ) => ModelDocCompileArtifact.FromBytes( Resource( [(byte)++compileCount] ) ) );

		Assert.IsFalse( result.Success );
		Assert.AreEqual( 2, result.Failures.Count );
		Assert.IsTrue( result.Failures.Exists( x => x.SourcePath == "broken.vmdl" ) );
		Assert.IsTrue( result.Failures.Exists( x => x.Message.Contains( "bytes differ" ) ) );
	}

	[TestMethod]
	public void VerifiesLegacySourcesByCompiledDataBlock()
	{
		using var directory = new TemporaryDirectory();
		const string legacyHeader = "<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:modeldoc29:version{3cec427c-1b0e-4d48-a90a-0436f33a6041} -->";
		File.WriteAllText( Path.Combine( directory.Path, "legacy.vmdl" ), $$"""
			{{legacyHeader}}
			{
				rootNode =
					{
						_class = "RootNode"
					}
			}
			""" );

		var result = ModelDocCorpusVerifier.VerifyDirectory( directory.Path, ( _, source ) =>
		{
			var resource = Resource( [42] );
			Array.Resize( ref resource, resource.Length + 1 );
			resource[^1] = (byte)source.Length;
			return ModelDocCompileArtifact.FromBytes( resource );
		} );

		Assert.IsTrue( result.Success );
		Assert.AreEqual( 0, result.CurrentFormatCompared );
		Assert.AreEqual( 1, result.UpgradedCompared );
	}

	private static byte[] Resource( byte[] data )
	{
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter( stream, Encoding.ASCII, leaveOpen: true );
		writer.Write( 28 + data.Length );
		writer.Write( (ushort)1 );
		writer.Write( (ushort)1 );
		writer.Write( 8u );
		writer.Write( 1u );
		writer.Write( Encoding.ASCII.GetBytes( "DATA" ) );
		writer.Write( 8u );
		writer.Write( (uint)data.Length );
		writer.Write( data );
		return stream.ToArray();
	}

	private sealed class TemporaryDirectory : IDisposable
	{
		public string Path { get; } = System.IO.Path.Combine(
			System.IO.Path.GetTempPath(), $"modeldoc-verifier-{Guid.NewGuid():N}" );

		public TemporaryDirectory()
		{
			Directory.CreateDirectory( Path );
		}

		public void Dispose()
		{
			Directory.Delete( Path, recursive: true );
		}
	}
}
