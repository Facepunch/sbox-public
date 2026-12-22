using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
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

	/// <summary>
	/// Compile and decode an immutable preview snapshot on a worker. Spread native
	/// mesh and material creation across editor frames before publishing the model.
	/// </summary>
	public static async Task<Model> CreatePreviewAsync( string sourcePath, string sourceText, CancellationToken cancellation )
	{
		if ( !Path.IsPathFullyQualified( sourcePath ) )
			throw new ArgumentException( "Preview requires an absolute source path.", nameof( sourcePath ) );

		var content = Graphics.BorealisVulkanContent;
		var result = new TaskCompletionSource<IEnumerable<Model>>( TaskCreationOptions.RunContinuationsAsynchronously );
		var thread = new Thread( () =>
		{
			try
			{
				cancellation.ThrowIfCancellationRequested();
				var artifact = CompileToBytes( sourcePath, sourceText );
				cancellation.ThrowIfCancellationRequested();
				if ( !artifact.Success )
					throw new InvalidDataException( "Could not compile the preview." );

				var create = VmdlImporter.Prepare( "", artifact.CompiledData, path => content?.TryRead( path ), path => Material.Load( path ) );
				result.SetResult( create );
			}
			catch ( OperationCanceledException ) when ( cancellation.IsCancellationRequested )
			{
				result.SetCanceled( cancellation );
			}
			catch ( Exception exception )
			{
				result.SetException( exception );
			}
		}, global::Editor.ContentCompilerHost.JobStackSize )
		{
			IsBackground = true,
			Name = "ModelDoc preview"
		};
		thread.Start();
		var steps = await result.Task;
		cancellation.ThrowIfCancellationRequested();
		var timer = System.Diagnostics.Stopwatch.StartNew();
		foreach ( var model in steps )
		{
			if ( model is not null )
				return model;

			// A single native operation cannot be interrupted.
			if ( timer.Elapsed.TotalMilliseconds < 3 )
				continue;

			await global::Editor.EditorUtility.NextFrame();
			cancellation.ThrowIfCancellationRequested();
			timer.Restart();
		}
		throw new InvalidDataException( "The preview model could not be loaded." );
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
