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
		foreach ( var prefix in new[] { "", "Sandbox.", "global::", "global::Sandbox." } )
		{
			foreach ( var suffix in new[] { "", "Attribute" } )
			{
				var spelling = prefix + name + suffix;
				var source = $"[{spelling}] class C {{}}";
				Assert.IsTrue( TypeLibraryScriptResolver.IsNetworkingAttributeName( spelling ), spelling );
				Assert.IsTrue( ScriptSystem.ParseOneScriptFile( "attribute.csx", source, default ).HasNetworkingAttributes, source );

				var metadataName = prefix + name.Replace( '.', '+' ) + suffix;
				Assert.IsTrue( TypeLibraryScriptResolver.IsNetworkingAttributeName( metadataName ), metadataName );
				Assert.IsTrue( TypeLibraryScriptResolver.MayContainNetworkingAttribute( $"[{metadataName}]" ), metadataName );
			}
		}
	}

	/// <summary>
	/// Networking discovery preserves the meaning of authored syntax, including escaped and
	/// Unicode identifiers, disabled source, and recovered attribute lists.
	/// </summary>
	[TestMethod]
	[DataRow( "[Sglobal::ync] class C {}", true )]
	[DataRow( "/* [[ */ [Other, global::Sandbox.Rpc /* [ */ .HostAttribute] class C {}", true )]
	[DataRow( @"class C { [S\u0079nc] int X; }", true )]
	[DataRow( "class C { [S\u200Cync] int X; }", true )]
	[DataRow( "class C { void F(){ [Rpc.Owner] void G(){} } }", true )]
	[DataRow( "#line 77 \"[Sync].csx\"\n/* [Rpc.Host] */ class C { int[] X = [1]; }", false )]
	[DataRow( "#if false\n[Sync] class C{}\n#endif\nclass D{}", false )]
	[DataRow( "class C { string Name = \"[Rpc.Broadcast]\"; [SyncLater] int X; }", false )]
	[DataRow( "class C { [Other, Sync int X; }", true )]
	public void ScriptNetworkingAttributeDiscoveryPreservesSyntax( string source, bool expected )
	{
		var parsed = ScriptSystem.ParseOneScriptFile( "attribute.csx", source, default );

		Assert.AreEqual( expected, parsed.HasNetworkingAttributes );
	}
}
