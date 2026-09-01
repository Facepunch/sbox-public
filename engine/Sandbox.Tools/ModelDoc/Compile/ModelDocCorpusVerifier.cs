using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Sandbox.ModelDoc.Document;

namespace Sandbox.ModelDoc.Compile;

public static class ModelDocCorpusVerifier
{
	private static readonly Regex s_modelDocFormatField = new(
		@"(?<!\S)format\s*:\s*modeldoc[A-Za-z0-9_]*(?=\s*:)",
		RegexOptions.CultureInvariant | RegexOptions.IgnoreCase );

	public static ModelDocCorpusVerificationResult VerifyDirectory(
		string contentRoot,
		ModelDocCompileFunction compileFunction = null )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( contentRoot );
		if ( !Directory.Exists( contentRoot ) )
			throw new DirectoryNotFoundException( $"ModelDoc content root does not exist: {contentRoot}" );

		compileFunction ??= ModelDocCompiler.CompileToBytes;
		var result = new ModelDocCorpusVerificationResult();

		foreach ( var file in Directory.EnumerateFiles( contentRoot, "*.vmdl", SearchOption.AllDirectories ) )
		{
			var relative = Path.GetRelativePath( contentRoot, file ).Replace( '\\', '/' );
			var original = File.ReadAllText( file );
			var declaresModelDoc = DeclaresModelDocFormat( original );

			Kv3Document sourceKv3;
			ModelDocDocument document;
			try
			{
				sourceKv3 = Kv3TextSerializer.Parse( original );
				document = ModelDocDocument.Parse( original, relative );
			}
			catch ( Exception exception ) when ( exception is ModelDocDocumentException or Kv3ParseException )
			{
				if ( declaresModelDoc )
					result.Failures.Add( new ModelDocCorpusFailure( relative, exception.Message ) );
				else
					result.SkippedNonModelDoc++;
				continue;
			}

			result.ModelDocs++;
			var compilePath = Path.GetFullPath( file );
			var baseline = compileFunction( compilePath, original );
			if ( !baseline.Success || baseline.CompiledData is null )
			{
				result.Failures.Add( new ModelDocCorpusFailure( relative, "The original source did not compile." ) );
				continue;
			}

			var managed = ModelDocCompiler.Compile( document, relative,
				new ModelDocCompileOptions
				{
					CompileFunction = ( _, source ) => compileFunction( compilePath, source )
				} );
			if ( !managed.Success || managed.CompiledData is null )
			{
				result.Failures.Add( new ModelDocCorpusFailure( relative, managed.Message ) );
				continue;
			}

			var sourceVersion = ModelDocFormats.ResolveFromHeader( sourceKv3.Header ).Version;
			if ( sourceVersion == ModelDocFormats.CurrentVersion )
			{
				result.CurrentFormatCompared++;
				if ( !baseline.CompiledData.AsSpan().SequenceEqual( managed.CompiledData ) )
					result.Failures.Add( new ModelDocCorpusFailure( relative, "Current-format compiled bytes differ." ) );
				continue;
			}

			result.UpgradedCompared++;
			if ( FindBlockDifference( baseline.CompiledData, managed.CompiledData ) is { } difference )
				result.Failures.Add( new ModelDocCorpusFailure( relative, $"Upgraded source: {difference}" ) );
		}

		return result;
	}

	internal static bool DeclaresModelDocFormat( string source )
	{
		var headerStart = source.IndexOf( "<!--", StringComparison.Ordinal );
		if ( headerStart < 0 || source[..headerStart].Any( c => !char.IsWhiteSpace( c ) ) )
			return false;

		var headerEnd = source.IndexOf( "-->", headerStart, StringComparison.Ordinal );
		if ( headerEnd < 0 )
			return false;

		var header = source[(headerStart + 4)..headerEnd];
		var firstToken = header.TrimStart();
		if ( !firstToken.StartsWith( "kv3", StringComparison.OrdinalIgnoreCase ) ||
			(firstToken.Length > 3 && !char.IsWhiteSpace( firstToken[3] )) )
		{
			return false;
		}

		return s_modelDocFormatField.IsMatch( header );
	}

	// Edit info records the source text, which an upgrade changes on purpose
	private static readonly string[] s_editInfoBlocks = ["RED2", "REDI"];

	// Null when every block but the edit info matches.
	internal static string FindBlockDifference( byte[] baseline, byte[] managed )
	{
		if ( !TryGetBlocks( baseline, out var expected ) || !TryGetBlocks( managed, out var actual ) )
			return "a compiled resource has an unreadable block table.";

		expected.RemoveAll( x => s_editInfoBlocks.Contains( x.Type ) );
		actual.RemoveAll( x => s_editInfoBlocks.Contains( x.Type ) );

		var expectedLayout = string.Join( ", ", expected.Select( x => x.Type ) );
		var actualLayout = string.Join( ", ", actual.Select( x => x.Type ) );
		if ( expectedLayout != actualLayout )
			return $"compiled blocks differ ({expectedLayout} vs {actualLayout}).";

		for ( var i = 0; i < expected.Count; i++ )
		{
			if ( !expected[i].Data.SequenceEqual( actual[i].Data ) )
				return $"compiled {expected[i].Type} block differs.";
		}

		return null;
	}

	private static bool TryGetBlocks( byte[] compiled, out List<(string Type, byte[] Data)> blocks )
	{
		blocks = [];
		if ( compiled is null || compiled.Length < 16 )
			return false;

		using var stream = new MemoryStream( compiled, writable: false );
		using var reader = new BinaryReader( stream, Encoding.ASCII, leaveOpen: true );

		_ = reader.ReadUInt32();
		_ = reader.ReadUInt16();
		_ = reader.ReadUInt16();
		var blockOffsetPosition = stream.Position;
		var blockOffset = reader.ReadUInt32();
		var blockCount = reader.ReadUInt32();
		var tablePosition = blockOffsetPosition + blockOffset;
		if ( tablePosition < 0 || tablePosition > compiled.Length - blockCount * 12L )
			return false;

		stream.Position = tablePosition;
		for ( var i = 0; i < blockCount; i++ )
		{
			var type = Encoding.ASCII.GetString( reader.ReadBytes( 4 ) );
			var entryPosition = stream.Position;
			var offset = reader.ReadUInt32();
			var size = reader.ReadUInt32();
			var dataPosition = entryPosition + offset;
			if ( dataPosition < 0 || dataPosition + size > compiled.Length )
				return false;

			blocks.Add( (type, compiled.AsSpan( (int)dataPosition, (int)size ).ToArray()) );
		}

		return true;
	}
}

public sealed class ModelDocCorpusVerificationResult
{
	public int ModelDocs { get; internal set; }
	public int CurrentFormatCompared { get; internal set; }
	public int UpgradedCompared { get; internal set; }
	public int SkippedNonModelDoc { get; internal set; }
	public List<ModelDocCorpusFailure> Failures { get; } = [];
	public bool Success => ModelDocs > 0 && Failures.Count == 0;
}

public readonly record struct ModelDocCorpusFailure( string SourcePath, string Message );
