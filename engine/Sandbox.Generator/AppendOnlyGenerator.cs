using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Sandbox.Generator;

/// <summary>Check engine message fields and RPC parameters against the append-only wire schema.</summary>
[Generator]
public sealed class AppendOnlyGenerator : IIncrementalGenerator
{
	static readonly DiagnosticDescriptor InvalidLayout = new( "SBPK001", "Incompatible network layout", "{0}", "Networking", DiagnosticSeverity.Error, true );
	static readonly DiagnosticDescriptor MissingLayout = new( "SBPK002", "Unrecorded network layout", "Append this line to AppendOnly.schema: {0}", "Networking", DiagnosticSeverity.Error, true );

	public void Initialize( IncrementalGeneratorInitializationContext context )
	{
		var types = context.SyntaxProvider.ForAttributeWithMetadataName( "Sandbox.BytePack+AppendOnlyAttribute",
			static ( node, _ ) => node is TypeDeclarationSyntax,
			static ( ctx, _ ) => (INamedTypeSymbol)ctx.TargetSymbol );

		var rpcs = context.SyntaxProvider.CreateSyntaxProvider(
			static ( node, _ ) => node is MethodDeclarationSyntax { AttributeLists.Count: > 0 },
			static ( ctx, token ) => ctx.SemanticModel.GetDeclaredSymbol( ctx.Node, token ) as IMethodSymbol )
			.Where( static method => method is not null && method.GetAttributes().Any( a => a.AttributeClass?.BaseType?.ToDisplayString() == "Sandbox.RpcAttribute" ) );

		var schemas = context.AdditionalTextsProvider.Where( static file => Path.GetFileName( file.Path ) == "AppendOnly.schema" );
		context.RegisterSourceOutput( schemas.Combine( types.Collect() ).Combine( rpcs.Collect() ), static ( output, pair ) =>
		{
			var schema = pair.Left.Left.GetText( output.CancellationToken );
			if ( schema is null )
			{
				output.ReportDiagnostic( Diagnostic.Create( InvalidLayout, Location.None, "Cannot read AppendOnly.schema" ) );
				return;
			}

			// Each extension gets its own line so the original layout stays intact.
			var expected = new Dictionary<string, (int OriginalCount, List<string> Fields)>();
			foreach ( var line in schema.Lines )
			{
				var parts = line.ToString().Split( [' '], StringSplitOptions.RemoveEmptyEntries );
				if ( parts.Length == 0 ) continue;
				if ( !expected.TryGetValue( parts[0], out var layout ) )
					expected.Add( parts[0], layout = (parts.Length - 1, new()) );
				layout.Fields.AddRange( parts.Skip( 1 ) );
			}

			var messages = new HashSet<ISymbol>( pair.Left.Right, SymbolEqualityComparer.Default );
			foreach ( var type in pair.Left.Right )
			{
				var name = type.ToDisplayString();
				var location = type.Locations[0];
				if ( type.DeclaringSyntaxReferences.Length != 1 || type.IsRefLikeType )
				{
					output.ReportDiagnostic( Diagnostic.Create( InvalidLayout, location, $"{name} must be a non-ref struct with a single declaration." ) );
					continue;
				}

				var fields = type.GetMembers().OfType<IFieldSymbol>().Where( f => !f.IsStatic )
					.OrderBy( f => f.Locations[0].SourceSpan.Start ).ToArray();
				foreach ( var field in fields )
					CheckNested( field, field.Type );

				CheckLayout( name, location, fields.Select( f => Field( f.AssociatedSymbol?.Name ?? f.Name, f.Type ) ).ToArray() );
			}

			var aliases = new List<(int Local, int Wire)>();
			var names = new HashSet<string>();
			foreach ( var method in pair.Right )
			{
				var methodName = $"{method.ContainingType}.{method.Name}";
				var name = method.IsStatic ? $"rpc:static:{methodName}" : $"rpc:{methodName}";
				var location = method.Locations[0];
				if ( !names.Add( methodName ) )
				{
					output.ReportDiagnostic( Diagnostic.Create( InvalidLayout, location, $"Engine RPCs must have unique names within their type: {name}." ) );
					continue;
				}

				foreach ( var parameter in method.Parameters )
					CheckNested( parameter, parameter.Type );

				// The first schema line fixes the wire identity. Later lines may only add optional parameters.
				if ( expected.TryGetValue( name, out var layout ) && method.Parameters.Length > layout.OriginalCount )
				{
					if ( method.Parameters.Skip( layout.OriginalCount ).Any( p => !p.HasExplicitDefaultValue ) )
						output.ReportDiagnostic( Diagnostic.Create( InvalidLayout, location, $"New parameters on {name} need explicit defaults." ) );

					aliases.Add( (CodeGen.GetUniqueMethodIdentity( method ), CodeGen.GetUniqueMethodIdentity( method, layout.OriginalCount )) );
				}

				CheckLayout( name, location, method.Parameters.Select( p => Field( p.Name, p.Type ) ).ToArray() );
			}

			output.AddSource( "RpcIdentities.g.cs", $$"""
				namespace Sandbox;
				public static partial class Rpc
				{
					internal static int ToWireId( int id ) => id switch { {{string.Concat( aliases.Select( a => $"{a.Local} => {a.Wire}, " ) )}}_ => id };
					internal static int FromWireId( int id ) => id switch { {{string.Concat( aliases.Select( a => $"{a.Wire} => {a.Local}, " ) )}}_ => id };
				}
				""" );

			static string Field( string name, ITypeSymbol type ) => $"{name}:{type.ToDisplayString().Replace( " ", "" )}";

			void CheckNested( ISymbol member, ITypeSymbol type )
			{
				foreach ( var nested in NestedStructs( type ) )
				{
					if ( SymbolEqualityComparer.Default.Equals( nested.ContainingAssembly, member.ContainingAssembly ) && !messages.Contains( nested ) )
						output.ReportDiagnostic( Diagnostic.Create( InvalidLayout, member.Locations[0], $"Nested message {nested} also needs [BytePack.AppendOnly]." ) );
				}
			}

			void CheckLayout( string name, Location location, string[] actual )
			{
				var recorded = expected.TryGetValue( name, out var layout );
				var saved = layout.Fields ?? [];
				expected.Remove( name );

				if ( !actual.Take( saved.Count ).SequenceEqual( saved ) )
				{
					output.ReportDiagnostic( Diagnostic.Create( InvalidLayout, location,
						$"{name} must start with {string.Join( " ", saved )}. Only append new fields." ) );
				}
				else if ( !recorded || actual.Length > saved.Count )
				{
					output.ReportDiagnostic( Diagnostic.Create( MissingLayout, location, $"{name} {string.Join( " ", actual.Skip( saved.Count ) )}".TrimEnd() ) );
				}
			}

			foreach ( var name in expected.Keys )
				output.ReportDiagnostic( Diagnostic.Create( InvalidLayout, Location.None, $"{name} was removed, renamed or lost its network attribute." ) );
		} );
	}

	static IEnumerable<INamedTypeSymbol> NestedStructs( ITypeSymbol type )
	{
		if ( type is IArrayTypeSymbol array )
			return NestedStructs( array.ElementType );

		if ( type is not INamedTypeSymbol named )
			return [];

		if ( named.IsGenericType )
			return named.TypeArguments.SelectMany( NestedStructs );

		return named.TypeKind == TypeKind.Struct && named.SpecialType == SpecialType.None ? [named] : [];
	}
}
