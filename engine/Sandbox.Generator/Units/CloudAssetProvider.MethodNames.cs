using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Runtime.CompilerServices;

namespace Sandbox.Generator;

internal static partial class CloudAssetProvider
{
	private static readonly ConditionalWeakTable<MetadataId, string[]> ReferenceNames = new();
	private static readonly ConditionalWeakTable<SyntaxTree, string[]> SourceNames = new();

	/// <summary>
	/// Collects names that may bind to an attributed provider, including custom providers in addons.
	/// An uninspectable reference falls back to ordinary binding. The final decision always uses the symbol.
	/// </summary>
	internal static HashSet<string> GetMethodNames( CSharpCompilation compilation )
	{
		var names = new HashSet<string>( StringComparer.Ordinal );
		foreach ( var tree in compilation.SyntaxTrees )
		{
			names.UnionWith( SourceNames.GetValue( tree, CollectSourceNames ) );
		}

		foreach ( var reference in compilation.References )
		{
			if ( reference is not PortableExecutableReference pe )
			{
				return null;
			}

			try
			{
				var id = pe.GetMetadataId();
				if ( !ReferenceNames.TryGetValue( id, out var methods ) )
				{
					methods = ReferenceNames.GetValue( id, _ => CollectReferenceNames( pe ) );
				}

				names.UnionWith( methods );
			}
			catch ( Exception e ) when ( e is IOException or BadImageFormatException )
			{
				return null;
			}
		}

		return names;
	}

	// Source attributes can be aliased. Including every attributed method is cheap and conservative.
	private static string[] CollectSourceNames( SyntaxTree tree )
	{
		var names = new HashSet<string>( StringComparer.Ordinal );
		foreach ( var list in tree.GetRoot().DescendantNodes().OfType<AttributeListSyntax>() )
		{
			switch ( list.Parent )
			{
				case MethodDeclarationSyntax method:
					names.Add( method.Identifier.ValueText );
					break;
				case LocalFunctionStatementSyntax local:
					names.Add( local.Identifier.ValueText );
					break;
				case DelegateDeclarationSyntax:
					names.Add( "Invoke" );
					break;
			}
		}

		return names.ToArray();
	}

	private static string[] CollectReferenceNames( PortableExecutableReference reference )
	{
		using var metadata = reference.GetMetadata();
		var names = new HashSet<string>( StringComparer.Ordinal );
		if ( metadata is AssemblyMetadata assembly )
		{
			foreach ( var module in assembly.GetModules() )
			{
				CollectModuleNames( module.GetMetadataReader(), names );
			}
		}
		else if ( metadata is ModuleMetadata module )
		{
			CollectModuleNames( module.GetMetadataReader(), names );
		}

		return names.ToArray();
	}

	private static void CollectModuleNames( MetadataReader reader, HashSet<string> names )
	{
		var constructors = new Dictionary<EntityHandle, bool>();
		foreach ( var handle in reader.CustomAttributes )
		{
			var attribute = reader.GetCustomAttribute( handle );
			if ( attribute.Parent.Kind != HandleKind.MethodDefinition ) continue;

			if ( !constructors.TryGetValue( attribute.Constructor, out var isProvider ) )
			{
				var type = attribute.Constructor.Kind == HandleKind.MethodDefinition
					? reader.GetMethodDefinition( (MethodDefinitionHandle)attribute.Constructor ).GetDeclaringType()
					: reader.GetMemberReference( (MemberReferenceHandle)attribute.Constructor ).Parent;
				var name = type.Kind switch
				{
					HandleKind.TypeDefinition => reader.GetTypeDefinition( (TypeDefinitionHandle)type ).Name,
					HandleKind.TypeReference => reader.GetTypeReference( (TypeReferenceHandle)type ).Name,
					_ => default
				};
				// Includes generic attribute constructors and the simple-name matches accepted by HasAttribute.
				isProvider = name.IsNil || reader.StringComparer.StartsWith( name, AttributeName );
				constructors.Add( attribute.Constructor, isProvider );
			}

			if ( isProvider )
			{
				var method = reader.GetMethodDefinition( (MethodDefinitionHandle)attribute.Parent );
				names.Add( reader.GetString( method.Name ) );
			}
		}
	}
}
