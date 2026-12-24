using System.Linq;

namespace ScriptingTests;

public partial class ScriptLoadingTests
{
	/// <summary>
	/// Qualified, unqualified, and suffixed networking names recognized by the resolver survive
	/// the source prefilter. Nested CLR names use a plus sign in metadata and a dot in C#.
	/// </summary>
	[TestMethod]
	[DataRow( "Sync" )]
	[DataRow( "Rpc.Broadcast" )]
	[DataRow( "Rpc.Host" )]
	[DataRow( "Rpc.Owner" )]
	public void RecognizedNetworkingAttributeNamesSurviveSourceFilter( string name )
	{
		var resolver = new TypeLibraryScriptResolver( Game.TypeLibrary );
		foreach ( var prefix in new[] { "", "Sandbox.", "global::", "global::Sandbox." } )
		{
			foreach ( var suffix in new[] { "", "Attribute" } )
			{
				var spelling = prefix + name + suffix;
				Assert.IsTrue( TypeLibraryScriptResolver.MayContainNetworkingAttribute( $"[{spelling}]" ), spelling );

				var metadataName = prefix + name.Replace( '.', '+' ) + suffix;
				var lookup = suffix.Length == 0 ? metadataName + "Attribute" : metadataName;
				var resolved = resolver.ResolveType( lookup );
				Assert.IsTrue( TypeLibraryScriptResolver.IsNetworkingAttribute( resolved ), lookup );
				Assert.IsTrue( TypeLibraryScriptResolver.MayContainNetworkingAttribute( $"[{metadataName}]" ), metadataName );
			}
		}
	}

	/// <summary>
	/// Binding uses resolved metadata. Text in comments and inactive branches never creates wrappers.
	/// </summary>
	[TestMethod]
	public void NetworkingCommentsLeaveOrdinaryPropertiesAlone()
	{
		var result = Game.Scripting.LoadFile( "plain.csx", """
			class Plain : Component
			{
				// [Sync]
				#if false
				[Sync]
				#endif
				public int Value { get; set; }
			}
			""" );
		Assert.IsTrue( result.Success, string.Join( "\n", result.Diagnostics ) );
		var type = Game.TypeLibrary.GetType( "Plain" ).TargetType;
		Assert.IsFalse( ReflectionQueryCache.SyncProperties( type ).Any( entry => entry.Property.Name == "Value" ) );
	}

	/// <summary>
	/// Escaping a letter in Sync must not defer malformed accessor syntax until first use.
	/// </summary>
	[TestMethod]
	public void EscapedSyncValidatesAccessorSyntax()
	{
		var result = Game.Scripting.LoadFile( "escaped.csx", """
			class Escaped : Component
			{
				[S\u0079nc] public int Score { get { return 1 + ; } set { } }
			}
			""" );
		Assert.IsFalse( result.Published );
		Assert.IsTrue( result.Diagnostics.Any( error => error.FilePath == "escaped.csx" && error.Line == 3 ) );
	}
}
