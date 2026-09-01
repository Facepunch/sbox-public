using Sandbox.ModelDoc.Compile;
using System;
using System.IO;

namespace Editor.ModelDoc;

internal static class ModelDocVerificationCommands
{
	[ConCmd( "modeldoc_verify_corpus" )]
	public static void VerifyCorpus( string contentRoot = "" )
	{
		contentRoot = string.IsNullOrWhiteSpace( contentRoot )
			? Path.GetFullPath( Path.Combine( AppContext.BaseDirectory, "..", "..", "core" ) )
			: Path.GetFullPath( contentRoot );

		Log.Info( $"Verifying ModelDoc corpus at {contentRoot}" );
		var result = ModelDocCorpusVerifier.VerifyDirectory( contentRoot );
		foreach ( var failure in result.Failures )
			Log.Error( $"{failure.SourcePath}: {failure.Message}" );

		var summary =
			$"ModelDoc corpus: {result.ModelDocs} documents, " +
			$"{result.CurrentFormatCompared} current-format, {result.UpgradedCompared} upgraded, " +
			$"{result.SkippedNonModelDoc} skipped, {result.Failures.Count} failures.";

		if ( result.Success )
			Log.Info( summary );
		else
			Log.Error( summary );
	}
}
