using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;

namespace Facepunch.Steps;

/// <summary>
/// Checks the ReadyToRun images a Windows Retail build makes (ScriptRuntimeImages) came from the crossgen2 of the runtime build in
/// game/bin/dotnet. A stock crossgen2 embeds the stock JIT, whose code lacks that build's JIT fixes, and the images run in place of
/// their IL until a method tiers up. No SboxBuild state, so it's tested on its own.
/// </summary>
internal static class ReadyToRunImages
{
	const uint ReadyToRunSignature = 0x00525452; // "RTR"
	const uint CompilerIdentifierSection = 100; // READYTORUN_SECTION_COMPILER_IDENTIFIER

	/// <summary>
	/// The compiler identifier crossgen2 writes into every image it makes, "Crossgen2 " and its file version; null when
	/// <paramref name="path"/> isn't a ReadyToRun image.
	/// </summary>
	internal static string CompilerIdentifier( string path )
	{
		using var pe = new PEReader( File.OpenRead( path ) );
		var header = pe.PEHeaders.CorHeader?.ManagedNativeHeaderDirectory ?? default;
		if ( header.Size == 0 )
			return null;

		ReadOnlySpan<byte> image = pe.GetEntireImage().GetContent().AsSpan();
		var at = Offset( pe, header.RelativeVirtualAddress );
		if ( BitConverter.ToUInt32( image.Slice( at, 4 ) ) != ReadyToRunSignature )
			return null;

		// READYTORUN_HEADER: signature, major and minor version, flags, section count, then (type, rva, size) per section
		var sections = BitConverter.ToInt32( image.Slice( at + 12, 4 ) );
		for ( var i = 0; i < sections; i++ )
		{
			var entry = at + 16 + i * 12;
			if ( BitConverter.ToUInt32( image.Slice( entry, 4 ) ) != CompilerIdentifierSection )
				continue;

			var start = Offset( pe, BitConverter.ToInt32( image.Slice( entry + 4, 4 ) ) );
			var size = BitConverter.ToInt32( image.Slice( entry + 8, 4 ) );
			return Encoding.UTF8.GetString( image.Slice( start, size ) ).TrimEnd( '\0' );
		}

		return "";
	}

	static int Offset( PEReader pe, int rva )
	{
		foreach ( var section in pe.PEHeaders.SectionHeaders )
		{
			if ( rva >= section.VirtualAddress && rva < section.VirtualAddress + Math.Max( section.VirtualSize, section.SizeOfRawData ) )
				return rva - section.VirtualAddress + section.PointerToRawData;
		}

		throw new BadImageFormatException( $"RVA 0x{rva:X} is in no section" );
	}

	/// <summary>
	/// The identifier the crossgen2 at <paramref name="crossgen2"/> writes: "Crossgen2 " and its file version.
	/// </summary>
	internal static string IdentifierOf( string crossgen2 ) => $"Crossgen2 {FileVersionInfo.GetVersionInfo( crossgen2 ).FileVersion}";

	/// <summary>
	/// The runtime commit a crossgen2 was built from, the part of its product version after '+'.
	/// </summary>
	internal static string CommitOf( string crossgen2 ) => FileVersionInfo.GetVersionInfo( crossgen2 ).ProductVersion?.Split( '+' ) is [_, var commit] ? commit : null;

	/// <summary>
	/// The runtime commit a release's sbox-runtime.txt names on its "commit" line.
	/// </summary>
	internal static string CommitInManifest( string manifest ) => File.Exists( manifest )
		? File.ReadLines( manifest ).Select( line => line.Split( ' ', 2 ) ).FirstOrDefault( parts => parts is ["commit", _] )?[1].Trim()
		: null;

	/// <summary>
	/// What's wrong with the images in <paramref name="imagesDir"/>, or nothing: the crossgen2 in <paramref name="crossgen2Dir"/>
	/// must be the build of the runtime in <paramref name="dotnetDir"/> (the commit its version names, the commit both releases'
	/// sbox-runtime.txt name), and every image must carry its identifier and its IL's module version id, which the launchers
	/// compare before they load it.
	/// </summary>
	internal static List<string> Verify( string imagesDir, string ilDir, string crossgen2Dir, string dotnetDir )
	{
		var problems = new List<string>();
		var crossgen2 = Path.Combine( crossgen2Dir, "tools", "crossgen2.exe" );
		if ( !File.Exists( crossgen2 ) )
			return [$"No crossgen2 at {crossgen2}"];

		var runtimeCommit = CommitInManifest( Path.Combine( dotnetDir, "sbox-runtime.txt" ) );
		var releaseCommit = CommitInManifest( Path.Combine( crossgen2Dir, "sbox-runtime.txt" ) );
		var compilerCommit = CommitOf( crossgen2 );
		if ( runtimeCommit is null )
			problems.Add( $"{dotnetDir} names no runtime commit in sbox-runtime.txt" );
		else if ( releaseCommit != runtimeCommit || compilerCommit != runtimeCommit )
			problems.Add( $"{crossgen2} is a build of {compilerCommit ?? "an unknown commit"} (its release says {releaseCommit ?? "nothing"}), the runtime in {dotnetDir} of {runtimeCommit}" );

		var expected = IdentifierOf( crossgen2 );
		var images = Directory.Exists( imagesDir ) ? Directory.GetFiles( imagesDir, "*.dll" ) : [];
		if ( images.Length == 0 )
			problems.Add( $"No ReadyToRun images in {imagesDir}" );

		foreach ( var image in images )
		{
			var name = Path.GetFileName( image );
			var identifier = CompilerIdentifier( image );
			if ( identifier != expected )
				problems.Add( $"{name} was compiled by {(identifier is null ? "nothing (it's IL)" : $"\"{identifier}\"")}, not \"{expected}\" ({crossgen2})" );

			var il = Path.Combine( ilDir, name );
			if ( !File.Exists( il ) )
				problems.Add( $"{name} has no IL in {ilDir}" );
			else if ( ModuleVersionId( image ) != ModuleVersionId( il ) )
				problems.Add( $"{name} isn't an image of {il}: their module version ids differ, so the launchers would load the IL" );
		}

		return problems;
	}

	static Guid ModuleVersionId( string path )
	{
		using var pe = new PEReader( File.OpenRead( path ) );
		var metadata = pe.GetMetadataReader();
		return metadata.GetGuid( metadata.GetModuleDefinition().Mvid );
	}
}
