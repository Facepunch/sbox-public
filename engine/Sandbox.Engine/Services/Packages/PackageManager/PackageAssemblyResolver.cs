using Mono.Cecil;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Sandbox;

// Hotload resolves through this while it walks static fields. Upgrading it swaps in empty caches that are
// only refilled at the end of the swap, so anything resolved during the hotload isn't found.
[SkipHotload]
sealed class PackageAssemblyResolver : IAssemblyImageResolver
{
	static readonly ConcurrentDictionary<AssemblyNameReference, AssemblyDefinition> GlobalAssemblyCache = new( AssemblyNameComparer.Instance );

	ConcurrentDictionary<string, AssemblyDefinition> Assemblies = new( StringComparer.OrdinalIgnoreCase );
	readonly object packageResolveLock = new();

	// Added assemblies are only read by hotload, so they're parsed when it first asks rather than on load
	readonly ConcurrentDictionary<string, byte[]> Unparsed = new( StringComparer.OrdinalIgnoreCase );

	// Fast hotload can keep the original assembly running through several builds with the same name.
	// Keep its own bytes available for as long as an object can still refer to that assembly.
	readonly ConditionalWeakTable<Assembly, byte[]> loadedImages = new();

	internal void TrackLoadedImage( Assembly assembly, byte[] bytes ) => loadedImages.Add( assembly, bytes );

	/// <summary>
	/// Opens the original package image for this assembly instance. Hotload owns the returned definition.
	/// </summary>
	public AssemblyDefinition OpenAssemblyImage( Assembly assembly )
	{
		if ( !loadedImages.TryGetValue( assembly, out var bytes ) ) return null;

		return AssemblyDefinition.ReadAssembly( new MemoryStream( bytes, writable: false ), new ReaderParameters { AssemblyResolver = this } );
	}

	public Func<string, byte[]> PackageBytes { get; init; }

	public void Dispose()
	{
		if ( Assemblies is null )
			return;

		foreach ( var assm in Assemblies.Values )
			assm.Dispose();

		loadedImages.Clear();
		Assemblies = null;
	}

	// Streamed assemblies may not exist in an active package filesystem, but hotload still needs
	// their Cecil definitions to resolve dependencies. Package assemblies are always named after
	// their file, and only package.* names are ungated by the compiler, so anything else is rejected.
	internal void AddAssembly( byte[] bytes, string expectedName )
	{
		ObjectDisposedException.ThrowIf( Assemblies is null, this );

		string name;
		using ( var pe = new System.Reflection.PortableExecutable.PEReader( new MemoryStream( bytes ) ) )
		{
			var metadata = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader( pe );
			name = metadata.GetString( metadata.GetAssemblyDefinition().Name );
		}

		if ( !name.StartsWith( "package.", StringComparison.OrdinalIgnoreCase ) ||
			 !name.Equals( expectedName, StringComparison.OrdinalIgnoreCase ) )
		{
			throw new InvalidDataException( $"Assembly '{name}' does not match package '{expectedName}'" );
		}

		Unparsed[name] = bytes;
	}

	void ParseUnparsed( string name )
	{
		if ( !Unparsed.TryRemove( name, out var bytes ) )
			return;

		var stream = new MemoryStream( bytes );
		var options = new ReaderParameters { ReadingMode = ReadingMode.Immediate, InMemory = true, AssemblyResolver = this };
		var assembly = AssemblyDefinition.ReadAssembly( stream, options );

		// Rejoining a cached build can lower the version. Resolve dependencies against the current image.
		if ( Assemblies.TryGetValue( name, out var previous ) )
			previous.Dispose();

		Assemblies[name] = assembly;
	}

	public AssemblyDefinition Resolve( AssemblyNameReference name )
	{
		if ( Unparsed.ContainsKey( name.Name ) )
		{
			lock ( packageResolveLock )
				ParseUnparsed( name.Name );
		}

		if ( TryResolveFromCache( name, out var cached ) )
			return cached;

		if ( name.Name.StartsWith( "package.", StringComparison.OrdinalIgnoreCase ) && PackageBytes != null )
		{
			lock ( packageResolveLock )
			{
				if ( TryResolveFromCache( name, out var existing ) )
					return existing;

				var bytes = PackageBytes( name.Name );
				if ( bytes != null )
				{
					var ms = new MemoryStream( bytes );
					var options = new ReaderParameters { ReadingMode = ReadingMode.Immediate, InMemory = true, AssemblyResolver = this };
					var assm = AssemblyDefinition.ReadAssembly( ms, options );
					Assemblies[assm.Name.Name] = assm;
					return assm;
				}
			}
		}

		if ( !name.Name.StartsWith( "Sandbox.", StringComparison.OrdinalIgnoreCase ) &&
			 !name.Name.StartsWith( "System.", StringComparison.OrdinalIgnoreCase ) &&
			 name.Name != "Microsoft.AspNetCore.Components" )
			throw NotResolved( name );

		if ( GlobalAssemblyCache.TryGetValue( name, out var systemAssembly ) )
			return systemAssembly;

		lock ( GlobalAssemblyCache )
		{
			return GlobalAssemblyCache.GetOrAdd( name, FindAssemblyOnDisk );
		}
	}

	public AssemblyDefinition Resolve( AssemblyNameReference name, ReaderParameters parameters ) => Resolve( name );

	bool TryResolveFromCache( AssemblyNameReference name, out AssemblyDefinition assm )
	{
		assm = null;

		if ( Assemblies is null )
			return false;

		return Assemblies.TryGetValue( name.Name, out assm );
	}

	AssemblyDefinition FindAssemblyOnDisk( AssemblyNameReference name )
	{
		var dllName = $"{name.Name}.dll";
		var corePath = Path.GetDirectoryName( typeof( object ).Assembly.Location );
		var testPath = Path.Combine( corePath, dllName );

		if ( !File.Exists( testPath ) )
		{
			var gamePath = Path.GetDirectoryName( GetType().Assembly.Location );
			testPath = Path.Combine( gamePath, dllName );

			// Sandbox.Engine can be a ReadyToRun image from bin/<platform>/managed, beside only the other images
			// (LauncherEnvironment). The rest are in bin/managed.
			if ( !File.Exists( testPath ) )
				testPath = Path.GetFullPath( Path.Combine( gamePath, "..", "..", "managed", dllName ) );
		}

		if ( !File.Exists( testPath ) )
			throw NotResolved( name );

		var stream = new MemoryStream( File.ReadAllBytes( testPath ) );
		var options = new ReaderParameters { ReadingMode = ReadingMode.Immediate, InMemory = true, AssemblyResolver = this };
		return AssemblyDefinition.ReadAssembly( stream, options );
	}

	static Exception NotResolved( AssemblyNameReference name ) => new( $"Couldn't resolve '{name}'" );

	class AssemblyNameComparer : IEqualityComparer<AssemblyNameReference>
	{
		public static AssemblyNameComparer Instance { get; } = new();

		public bool Equals( AssemblyNameReference x, AssemblyNameReference y )
		{
			if ( ReferenceEquals( x, y ) )
				return true;
			if ( x is null || y is null )
				return false;
			return string.Equals( x.Name, y.Name, StringComparison.OrdinalIgnoreCase ) && x.Version.Equals( y.Version );
		}

		public int GetHashCode( AssemblyNameReference obj )
		{
			var hashCode = new HashCode();
			hashCode.Add( obj.Name, StringComparer.OrdinalIgnoreCase );
			hashCode.Add( obj.Version );
			return hashCode.ToHashCode();
		}
	}
}
