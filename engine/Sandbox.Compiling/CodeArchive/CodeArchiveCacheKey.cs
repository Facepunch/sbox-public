using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace Sandbox;

/// <summary>
/// Identifies the archived source and the compiler inputs that don't travel in the archive.
/// </summary>
internal static class CodeArchiveCacheKey
{
	static readonly ConditionalWeakTable<PortableExecutableReference, byte[]> referenceHashes = new();
	static readonly Guid[] toolchain =
	[
		typeof( Compiler ).Module.ModuleVersionId,
		typeof( CodeUpgrader.CodeUpgrade ).Module.ModuleVersionId,
		typeof( Generator.Processor ).Module.ModuleVersionId,
		typeof( Razor.RazorProcessor ).Module.ModuleVersionId,
		typeof( Compilation ).Module.ModuleVersionId,
		typeof( CSharpCompilation ).Module.ModuleVersionId,
		typeof( AdhocWorkspace ).Module.ModuleVersionId
	];

	internal static string Create( byte[] archive, string assemblyName, bool whitelist, bool allowUnsafe, bool fastHotload, bool upgradeSource, IReadOnlyList<PortableExecutableReference> references, IReadOnlyDictionary<string, string> absolutePaths = null, bool optimize = false )
	{
		using var inputs = new MemoryStream();
		using var writer = new BinaryWriter( inputs );
		writer.Write( assemblyName );
		writer.Write( whitelist );
		writer.Write( allowUnsafe );
		writer.Write( fastHotload );
		writer.Write( upgradeSource );
		writer.Write( optimize );
		writer.Write( SHA256.HashData( archive ) );

		foreach ( var version in toolchain )
			writer.Write( version.ToByteArray() );

		// Preserve reference order and aliases. Both affect what source binds to.
		foreach ( var reference in references )
		{
			writer.Write( referenceHashes.GetValue( reference, HashReference ) );
			writer.Write( (int)reference.Properties.Kind );
			writer.Write( reference.Properties.EmbedInteropTypes );
			writer.Write( reference.Properties.Aliases.Length );
			foreach ( var alias in reference.Properties.Aliases )
				writer.Write( alias );
		}

		// Archives hold relative paths. Absolute ones are baked into the DLL, so they're part of the key.
		if ( absolutePaths is not null )
		{
			foreach ( var (absolute, local) in absolutePaths.OrderBy( x => x.Key, StringComparer.Ordinal ) )
			{
				writer.Write( absolute );
				writer.Write( local );
			}
		}

		var hash = SHA256.HashData( inputs.GetBuffer().AsSpan( 0, (int)inputs.Length ) );
		return Convert.ToHexStringLower( hash );
	}

	// Bind the entire assembly to its inputs, even if a valid DLL is copied over another one.
	internal static byte[] Checksum( string key, byte[] bytes )
	{
		using var digest = IncrementalHash.CreateHash( HashAlgorithmName.SHA256 );
		digest.AppendData( Convert.FromHexString( key ) );
		digest.AppendData( bytes );
		return digest.GetHashAndReset();
	}

	static unsafe byte[] HashReference( PortableExecutableReference reference )
	{
		using var metadata = reference.GetMetadata();
		using var hash = IncrementalHash.CreateHash( HashAlgorithmName.SHA256 );
		void AddModule( ModuleMetadata module )
		{
			// Hash the metadata Roslyn actually sees. A package can supply its own version and module ID.
			var reader = module.GetMetadataReader();
			hash.AppendData( SHA256.HashData( new ReadOnlySpan<byte>( reader.MetadataPointer, reader.MetadataLength ) ) );
		}

		if ( metadata is AssemblyMetadata assembly )
		{
			foreach ( var module in assembly.GetModules() )
				AddModule( module );
		}
		else
		{
			AddModule( (ModuleMetadata)metadata );
		}

		return hash.GetHashAndReset();
	}
}
