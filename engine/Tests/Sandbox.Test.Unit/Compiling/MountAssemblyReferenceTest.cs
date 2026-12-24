using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace CompilingTests;

/// <summary>
/// The precompiled mounts in game/mounts load as they are, against the engine in game/bin/managed and the .NET runtime in
/// game/bin/dotnet. One built by a compiler from before a type or member it uses went away (a wrapper the compiler rewrote
/// framework calls to) fails here, instead of when a player mounts it. Read as metadata: nothing is loaded.
/// </summary>
[TestClass]
public class MountAssemblyReferenceTest
{
	static string Game()
	{
		var root = new DirectoryInfo( AppContext.BaseDirectory );
		while ( root is not null && !Directory.Exists( Path.Combine( root.FullName, "game", "mounts" ) ) )
			root = root.Parent;
		Assert.IsNotNull( root, "Run the tests from a repository checkout." );
		return Path.Combine( root.FullName, "game" );
	}

	public static IEnumerable<object[]> Mounts()
	{
		foreach ( var file in Directory.EnumerateFiles( Path.Combine( Game(), "mounts" ), "package.local.*.dll", SearchOption.AllDirectories ).Order() )
			yield return [Path.GetRelativePath( Game(), file ).Replace( '\\', '/' )];
	}

	[TestMethod]
	public void EveryMountIsChecked()
	{
		var mounts = Mounts().ToList();
		Assert.IsTrue( mounts.Count > 0, "no package.local.*.dll in game/mounts" );

		// A pointer git-lfs hasn't replaced has no metadata, and would pass for want of references
		foreach ( var mount in mounts )
		{
			using var pe = new PEReader( File.OpenRead( Path.Combine( Game(), (string)mount[0] ) ) );
			Assert.IsTrue( pe.HasMetadata, $"{mount[0]} isn't an assembly: is it a git-lfs pointer?" );
		}
	}

	[TestMethod]
	[DynamicData( nameof( Mounts ), DynamicDataSourceType.Method )]
	public void MountResolvesAgainstTheEngineAndRuntime( string mount )
	{
		var game = Game();
		var framework = Path.Combine( game, "bin", "dotnet", "shared", "Microsoft.NETCore.App" );
		Assert.IsTrue( Directory.Exists( framework ), $"No .NET runtime in {framework}: restore it (SboxBuild download-thirdparty)" );
		Assert.IsTrue( File.Exists( Path.Combine( game, "bin", "managed", "Sandbox.Engine.dll" ) ), "No engine in game/bin/managed: build it" );

		using var resolver = new References( [Path.Combine( game, "bin", "managed" ), .. Directory.GetDirectories( framework ).OrderDescending().Take( 1 ), Path.GetDirectoryName( Path.Combine( game, mount ) )] );
		var missing = resolver.Unresolved( Path.Combine( game, mount ) );

		Assert.AreEqual( 0, missing.Count, $"{mount} references what the engine and runtime don't have, so it can't load: rebuild it from the commit in game/mounts/.source-sha " +
			$"(the Build mounts step of .github/workflows/sbox_mounts_sync.yml).\n  {string.Join( "\n  ", missing )}" );
	}

	/// <summary>Assemblies by name from a few folders, first folder first, read as metadata.</summary>
	sealed class References( string[] folders ) : IDisposable
	{
		readonly Dictionary<string, PEReader> opened = new( StringComparer.OrdinalIgnoreCase );

		MetadataReader Open( string name )
		{
			if ( !opened.TryGetValue( name, out var pe ) )
			{
				var path = folders.Select( f => Path.Combine( f, name + ".dll" ) ).FirstOrDefault( File.Exists );
				pe = path is null ? null : new PEReader( File.OpenRead( path ) );
				opened[name] = pe;
			}

			return pe is { HasMetadata: true } ? pe.GetMetadataReader() : null;
		}

		public void Dispose()
		{
			foreach ( var pe in opened.Values ) pe?.Dispose();
		}

		/// <summary>The type <paramref name="ns"/>.<paramref name="name"/> in the assembly named, following type forwards.</summary>
		(MetadataReader, TypeDefinitionHandle)? Find( string assembly, string ns, string name, int depth = 0 )
		{
			var md = Open( assembly );
			if ( md is null || depth > 8 ) return null;

			foreach ( var h in md.TypeDefinitions )
			{
				var t = md.GetTypeDefinition( h );
				if ( t.GetDeclaringType().IsNil && md.StringComparer.Equals( t.Name, name ) && md.StringComparer.Equals( t.Namespace, ns ) )
					return (md, h);
			}

			foreach ( var h in md.ExportedTypes )
			{
				var e = md.GetExportedType( h );
				if ( e.Implementation.Kind == HandleKind.AssemblyReference && md.StringComparer.Equals( e.Name, name ) && md.StringComparer.Equals( e.Namespace, ns ) )
					return Find( md.GetString( md.GetAssemblyReference( (AssemblyReferenceHandle)e.Implementation ).Name ), ns, name, depth + 1 );
			}

			return null;
		}

		/// <summary>Every type reference, and member reference on a referenced type, of <paramref name="path"/> that doesn't resolve.</summary>
		public List<string> Unresolved( string path )
		{
			using var pe = new PEReader( File.OpenRead( path ) );
			var md = pe.GetMetadataReader();
			var missing = new SortedSet<string>( StringComparer.Ordinal );

			(MetadataReader, TypeDefinitionHandle)? Resolve( TypeReferenceHandle h )
			{
				var tr = md.GetTypeReference( h );
				var ns = md.GetString( tr.Namespace );
				var name = md.GetString( tr.Name );

				switch ( tr.ResolutionScope.Kind )
				{
					case HandleKind.AssemblyReference:
						var assembly = md.GetString( md.GetAssemblyReference( (AssemblyReferenceHandle)tr.ResolutionScope ).Name );
						if ( Open( assembly ) is null ) { missing.Add( $"assembly {assembly}" ); return null; }
						return Find( assembly, ns, name );

					case HandleKind.TypeReference:
						if ( Resolve( (TypeReferenceHandle)tr.ResolutionScope ) is not { } parent ) return null;
						foreach ( var nested in parent.Item1.GetTypeDefinition( parent.Item2 ).GetNestedTypes() )
						{
							if ( parent.Item1.StringComparer.Equals( parent.Item1.GetTypeDefinition( nested ).Name, name ) )
								return (parent.Item1, nested);
						}
						return null;

					default:
						return null; // this module's own
				}
			}

			string Describe( TypeReferenceHandle h )
			{
				var tr = md.GetTypeReference( h );
				var prefix = tr.ResolutionScope.Kind switch
				{
					HandleKind.TypeReference => Describe( (TypeReferenceHandle)tr.ResolutionScope ) + "+",
					HandleKind.AssemblyReference => $"[{md.GetString( md.GetAssemblyReference( (AssemblyReferenceHandle)tr.ResolutionScope ).Name )}]",
					_ => ""
				};
				var ns = md.GetString( tr.Namespace );
				return prefix + (ns.Length > 0 ? ns + "." : "") + md.GetString( tr.Name );
			}

			bool External( TypeReferenceHandle h )
			{
				var scope = md.GetTypeReference( h ).ResolutionScope;
				return scope.Kind == HandleKind.AssemblyReference || (scope.Kind == HandleKind.TypeReference && External( (TypeReferenceHandle)scope ));
			}

			foreach ( var h in md.TypeReferences )
			{
				if ( External( h ) && Resolve( h ) is null ) missing.Add( $"type {Describe( h )}" );
			}

			foreach ( var h in md.MemberReferences )
			{
				var member = md.GetMemberReference( h );
				var owner = OwnerTypeReference( md, member.Parent );
				if ( owner is not { } ownerHandle || !External( ownerHandle ) || Resolve( ownerHandle ) is not { } type ) continue;

				var name = md.GetString( member.Name );
				if ( !HasMember( type.Item1, type.Item2, name ) ) missing.Add( $"member {Describe( ownerHandle )}::{name}" );
			}

			return missing.ToList();
		}

		/// <summary>The type a member reference is on: a referenced type, or the generic type a generic instantiation is of.</summary>
		static TypeReferenceHandle? OwnerTypeReference( MetadataReader md, EntityHandle parent )
		{
			if ( parent.Kind == HandleKind.TypeReference ) return (TypeReferenceHandle)parent;
			if ( parent.Kind != HandleKind.TypeSpecification ) return null;

			var blob = md.GetBlobReader( md.GetTypeSpecification( (TypeSpecificationHandle)parent ).Signature );
			if ( blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance ) return null;
			blob.ReadSignatureTypeCode(); // class or value type
			var generic = blob.ReadTypeHandle();
			return generic.Kind == HandleKind.TypeReference ? (TypeReferenceHandle)generic : null;
		}

		/// <summary>Whether the type or a base type has a method or field named <paramref name="name"/>.</summary>
		bool HasMember( MetadataReader md, TypeDefinitionHandle handle, string name )
		{
			for ( var depth = 0; depth < 32; depth++ )
			{
				var type = md.GetTypeDefinition( handle );
				if ( type.GetMethods().Any( m => md.StringComparer.Equals( md.GetMethodDefinition( m ).Name, name ) )
					|| type.GetFields().Any( f => md.StringComparer.Equals( md.GetFieldDefinition( f ).Name, name ) ) )
					return true;

				var baseType = type.BaseType;
				if ( baseType.Kind == HandleKind.TypeDefinition )
				{
					handle = (TypeDefinitionHandle)baseType;
					continue;
				}

				if ( baseType.Kind == HandleKind.TypeSpecification )
				{
					// A generic base: its members are found on the generic type
					var blob = md.GetBlobReader( md.GetTypeSpecification( (TypeSpecificationHandle)baseType ).Signature );
					if ( blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance ) return false;
					blob.ReadSignatureTypeCode();
					baseType = blob.ReadTypeHandle();
					if ( baseType.Kind == HandleKind.TypeDefinition )
					{
						handle = (TypeDefinitionHandle)baseType;
						continue;
					}
				}

				if ( baseType.Kind != HandleKind.TypeReference ) return false;

				var reference = md.GetTypeReference( (TypeReferenceHandle)baseType );
				if ( reference.ResolutionScope.Kind != HandleKind.AssemblyReference ) return false;
				var found = Find( md.GetString( md.GetAssemblyReference( (AssemblyReferenceHandle)reference.ResolutionScope ).Name ), md.GetString( reference.Namespace ), md.GetString( reference.Name ) );
				if ( found is not { } next ) return false;
				(md, handle) = next;
			}

			return false;
		}
	}
}
