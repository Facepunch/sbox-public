using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using NativeEngine;
using Sandbox.ModelDoc.Document;

namespace Sandbox.ModelDoc.Compile;

// Managed produces and validates the source buffer; native still owns finalize, import, hull and LOD generation.
public static class ModelDocCompiler
{
	private const string SourceExtension = ".vmdl";

	private static readonly UTF8Encoding s_utf8NoBom = new( encoderShouldEmitUTF8Identifier: false );

	// Never mutates or saves the caller's document.
	public static ModelDocCompileResult Compile( ModelDocDocument document, string sourcePath, ModelDocCompileOptions options = null )
	{
		ArgumentNullException.ThrowIfNull( document );
		options ??= new ModelDocCompileOptions();

		if ( !TryValidateSourcePath( sourcePath, out var pathDiagnostic ) )
			return Failure( sourcePath, [pathDiagnostic] );

		ModelDocDocument working;
		try
		{
			// Re-parse so the upgrade and serialize happen on a copy.
			working = ModelDocDocument.Parse( Kv3TextSerializer.Write( document.Kv3 ), document.SourcePath );
		}
		catch ( ModelDocDocumentException exception )
		{
			return Failure( sourcePath, exception.Diagnostics );
		}

		var sourceText = working.Serialize();
		var diagnostics = working.Diagnostics;
		var blocking = diagnostics.Count( d => d.Severity == ModelDocDiagnosticSeverity.Error );

		var artifact = blocking > 0 ? default
			: options.CompileFunction is { } compile ? compile( sourcePath, sourceText )
			: DefaultCompileFunction( sourcePath, sourceText, options.ForceRebuild );
		var compileFailed = blocking == 0 && !artifact.Success;

		return new ModelDocCompileResult
		{
			Success = blocking == 0 && artifact.Success,
			SourceText = sourceText,
			CompiledData = artifact.CompiledData,
			Diagnostics = compileFailed
				? [.. diagnostics, new ModelDocDiagnostic( ModelDocDiagnosticSeverity.Error, "CompileFailed", "$", $"The resource compiler failed to compile '{sourcePath}'." )]
				: diagnostics,
			Message = blocking > 0 ? $"ModelDoc '{sourcePath}' was not compiled: it has {blocking} blocking diagnostic(s)."
				: compileFailed ? $"The resource compiler failed to compile ModelDoc '{sourcePath}'."
				: $"Compiled ModelDoc '{sourcePath}'."
		};
	}

	// In-memory compile for byte-for-byte baselines.
	public static unsafe ModelDocCompileArtifact CompileToBytes( string sourcePath, string sourceText )
	{
		ArgumentException.ThrowIfNullOrEmpty( sourcePath );
		ArgumentNullException.ThrowIfNull( sourceText );

		var bytes = s_utf8NoBom.GetBytes( sourceText );
		var nativeSourcePath = ResolveNativeSourcePath( sourcePath );
		fixed ( byte* dataPtr = bytes )
		{
			var compiledData = IResourceCompilerSystem.GenerateResourceBytes( nativeSourcePath, (IntPtr)dataPtr, bytes.Length );
			return ModelDocCompileArtifact.FromBytes( compiledData );
		}
	}

	private static ModelDocCompileArtifact DefaultCompileFunction( string sourcePath, string sourceText, bool force )
	{
		var nativeSourcePath = ResolveNativeSourcePath( sourcePath );
		return new()
		{
			Success = force
				? IResourceCompilerSystem.GenerateResourceFileForced( nativeSourcePath, sourceText, forceChildren: true )
				: Editor.AssetSystem.CompileResource( nativeSourcePath, sourceText )
		};
	}

	private static string ResolveNativeSourcePath( string sourcePath )
	{
		if ( Path.IsPathFullyQualified( sourcePath ) )
			return Path.GetFullPath( sourcePath );

		if ( Editor.AssetSystem.FindByPath( sourcePath ) is { AbsolutePath: { Length: > 0 } absolutePath } )
			return absolutePath;

		return Editor.FileSystem.Root.GetFullPath( $"/core/{sourcePath.Replace( '\\', '/' )}" );
	}

	private static bool TryValidateSourcePath( string sourcePath, out ModelDocDiagnostic diagnostic )
	{
		diagnostic = null;

		if ( string.IsNullOrWhiteSpace( sourcePath ) )
		{
			diagnostic = new ModelDocDiagnostic( ModelDocDiagnosticSeverity.Error, "SourcePathMissing", "$",
				"A ModelDoc compile requires a non-empty source asset path." );
			return false;
		}

		if ( !string.Equals( Path.GetExtension( sourcePath ), SourceExtension, StringComparison.OrdinalIgnoreCase ) )
		{
			diagnostic = new ModelDocDiagnostic( ModelDocDiagnosticSeverity.Error, "SourcePathExtension", "$",
				$"ModelDoc source path '{sourcePath}' must end in '{SourceExtension}'." );
			return false;
		}

		return true;
	}

	private static ModelDocCompileResult Failure( string sourcePath, IReadOnlyList<ModelDocDiagnostic> diagnostics ) => new()
	{
		Success = false,
		Diagnostics = diagnostics,
		Message = diagnostics.Count > 0
			? diagnostics[0].Message
			: $"Failed to compile ModelDoc '{sourcePath}'."
	};
}
