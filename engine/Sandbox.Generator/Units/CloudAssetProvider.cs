using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Linq;

namespace Sandbox.Generator;

/// <summary>
/// Records package assets referenced by calls to attributed provider methods.
/// </summary>
internal static partial class CloudAssetProvider
{
	private const string AttributeName = "CloudAssetProviderAttribute";

	internal static bool MayMatch( InvocationExpressionSyntax node, Worker worker )
	{
		var processor = worker.Processor;
		if ( !processor.GenerateCloudDependencies ) return false;

		// Without diagnostics, a nonliteral call cannot contribute a dependency.
		if ( processor.IgnoreDiagnostics )
			return node.ArgumentList.Arguments.Any( a => a.Expression is LiteralExpressionSyntax );

		var name = node.Expression switch
		{
			SimpleNameSyntax simple => simple.Identifier.ValueText,
			MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
			MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
			_ => null
		};

		return name is null || processor.CloudProviderNames is null || processor.CloudProviderNames.Contains( name );
	}

	internal static void RecordDependency( InvocationExpressionSyntax node, IMethodSymbol method, Worker worker )
	{
		if ( !method.HasAttribute( AttributeName ) ) return;

		if ( node.ArgumentList.Arguments.Count != 1 )
		{
			worker.AddError( node.GetLocation(), "Wrong argument count for a CloudAssetProvider" );
			return;
		}

		if ( node.ArgumentList.Arguments[0].Expression is not LiteralExpressionSyntax literal )
		{
			worker.AddError( node.GetLocation(), "Must use a string literal for a CloudAssetProvider" );
			return;
		}

		var packageIdent = literal.Token.ValueText;
		var path = worker.Processor.PackageAssetResolver( packageIdent );

		if ( path == null )
		{
			worker.AddError( node.GetLocation(), $"Could not resolve package asset {packageIdent}" );
			return;
		}

		if ( packageIdent.Contains( '\n' ) || packageIdent.Contains( '"' ) ) return;
		if ( path.Contains( '\n' ) || path.Contains( '"' ) ) return;

		worker.AddedCode += $"[assembly:Sandbox.Cloud.Asset( \"{packageIdent}\", \"{path}\" )]\n";

	}
}
