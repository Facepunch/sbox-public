using Sandbox.Engine;
using Sandbox.Internal;
using System;
using System.Reflection;
using System.Reflection.Emit;

namespace ScriptingTests;

/// <summary>
/// Script lookup preserves name precedence and observes catalog changes when reusing its snapshot.
/// </summary>
[TestClass]
public class ScriptTypeLookupTests
{
	/// <summary>
	/// Shares a catalog alias with an attribute.
	/// </summary>
	[Alias( "FilteredLookupAlias" )]
	public sealed class AliasedType;

	/// <summary>
	/// The attribute candidate for the shared alias.
	/// </summary>
	[Alias( "FilteredLookupAlias" )]
	public sealed class AliasedAttribute : Attribute;

	/// <summary>
	/// An ordinary type registered first under an explicit alias cannot hide an attribute with the same alias.
	/// </summary>
	[TestMethod]
	public void ExactAliasUsesFilteredCatalog()
	{
		var library = new TypeLibrary();
		try
		{
			library.AddTypes( [typeof( AliasedType )], true );
			var resolver = new TypeLibraryScriptResolver( library );
			Assert.AreEqual( typeof( AliasedType ), resolver.ResolveType( "FilteredLookupAlias", Breen.ResolveFilter.AnyType ) );
			Assert.IsNull( resolver.ResolveType( "FilteredLookupAlias", Breen.ResolveFilter.Attribute ) );

			library.AddTypes( [typeof( AliasedAttribute )], true );
			Assert.AreSame( typeof( AliasedAttribute ), resolver.ResolveType( "FilteredLookupAlias", Breen.ResolveFilter.Attribute ) );
			Assert.ThrowsException<ArgumentOutOfRangeException>( () => resolver.ResolveTypeFallback( "FilteredLookupAlias", (Breen.ResolveFilter)2 ) );
		}
		finally
		{
			library.Dispose();
		}
	}

	/// <summary>
	/// Exact names beat earlier simple matches, while top-level names beat earlier nested matches.
	/// Qualified nested names retain both CLR and C# spellings without accepting unrelated suffixes.
	/// </summary>
	[TestMethod]
	public void NamePrecedenceSurvivesSinglePassLookup()
	{
		var assembly = AssemblyBuilder.DefineDynamicAssembly( new AssemblyName( "LookupPrecedence" ), AssemblyBuilderAccess.RunAndCollect );
		var module = assembly.DefineDynamicModule( "Types" );
		var outer = module.DefineType( "LookupFixture.Outer", TypeAttributes.Public );
		var nestedInput = outer.DefineNestedType( "Input", TypeAttributes.NestedPublic ).CreateType();
		var nestedPick = outer.DefineNestedType( "Pick", TypeAttributes.NestedPublic ).CreateType();
		var middle = outer.DefineNestedType( "Middle", TypeAttributes.NestedPublic );
		var deep = middle.DefineNestedType( "Deep", TypeAttributes.NestedPublic ).CreateType();
		middle.CreateType();
		outer.CreateType();
		var topInput = module.DefineType( "LookupFixture.Input", TypeAttributes.Public ).CreateType();
		module.DefineType( "LookupFixture.Pick", TypeAttributes.Public ).CreateType();
		var exactPick = module.DefineType( "Pick", TypeAttributes.Public ).CreateType();
		var library = new TypeLibrary();
		try
		{
			var resolver = new TypeLibraryScriptResolver( library ) { IncomingAssemblies = [assembly] };
			Assert.AreSame( topInput, resolver.ResolveTypeFallback( "Input", Breen.ResolveFilter.AnyType ) );
			Assert.AreSame( exactPick, resolver.ResolveType( "Pick" ) );
			Assert.AreSame( nestedInput, resolver.ResolveType( "LookupFixture.Outer.Input" ) );
			Assert.AreSame( nestedInput, resolver.ResolveType( "LookupFixture.Outer+Input" ) );
			Assert.AreSame( nestedPick, resolver.ResolveTypeFallback( "Outer.Pick", Breen.ResolveFilter.AnyType ) );
			Assert.AreSame( deep, resolver.ResolveType( "LookupFixture.Outer.Middle.Deep" ) );
			Assert.AreSame( deep, resolver.ResolveType( "LookupFixture.Outer+Middle+Deep" ) );
			Assert.IsNull( resolver.ResolveType( "LookupFixture.Outer.Middle.deep" ) );
			Assert.IsNull( resolver.ResolveTypeFallback( "Missing.Outer.Pick", Breen.ResolveFilter.AnyType ) );
			Assert.IsNull( resolver.ResolveTypeFallback( "Input.Pick", Breen.ResolveFilter.AnyType ) );
		}
		finally
		{
			library.Dispose();
		}
	}

	/// <summary>
	/// An addon can register its own Light before or after the engine without changing a script's default import.
	/// Importing both namespaces requires the script to qualify the name.
	/// </summary>
	[TestMethod, DoNotParallelize]
	[DataRow( true )]
	[DataRow( false )]
	public void SandboxLightWinsInEitherRegistrationOrder( bool addonFirst )
	{
		var assembly = AssemblyBuilder.DefineDynamicAssembly( new AssemblyName( "LightAddon" ), AssemblyBuilderAccess.RunAndCollect );
		var addonLight = assembly.DefineDynamicModule( "Types" ).DefineType( "GoldSrc.Maps.Light", TypeAttributes.Public ).CreateType();
		var library = new TypeLibrary();
		var previous = GlobalContext.Current;
		var context = new GlobalContext { TypeLibrary = library };
		try
		{
			GlobalContext.Current = context;
			Type[] order = addonFirst ? [addonLight, typeof( Light )] : [typeof( Light ), addonLight];
			foreach ( var type in order )
			{
				library.AddTypes( [type], true );
			}
			library.AddTypes( [typeof( SpotLight )], true );

			var resolver = new TypeLibraryScriptResolver( library );
			Assert.AreSame( typeof( Light ), resolver.ResolveType( "Sandbox.Light", Breen.ResolveFilter.AnyType ) );
			Assert.IsNull( resolver.ResolveType( "Sandbox.Light", Breen.ResolveFilter.Attribute ) );
			Assert.IsNull( resolver.ResolveTypeFallback( "Light", Breen.ResolveFilter.Attribute ) );
			var collision = Assert.ThrowsException<Breen.ScriptException>( () => resolver.ResolveTypeFallback( "Light", Breen.ResolveFilter.AnyType ) );
			Assert.AreEqual( "SCR_TYPE_AMBIGUOUS", collision.Code );

			var scripting = context.Scripting;
			Assert.AreSame( typeof( Light ), scripting.Run<Type>( "SpotLight spot = null; Light light = spot; return typeof(Light);" ) );
			Assert.AreSame( addonLight, scripting.Run<Type>( "using GoldSrc.Maps; return typeof(GoldSrc.Maps.Light);" ) );
			var ambiguous = scripting.CreateScript( "using GoldSrc.Maps; return typeof(Light);" );
			Assert.IsFalse( ambiguous.Run() );
			Assert.AreEqual( "SCR_TYPE_AMBIGUOUS", ambiguous.LastError?.Code );
		}
		finally
		{
			context.Shutdown();
			GlobalContext.Current = previous;
			library.Dispose();
		}
	}

	/// <summary>
	/// The same resolver sees newly registered, removed, restored and incoming replacement types.
	/// No cached catalog snapshot can keep a removed type available to scripts.
	/// </summary>
	[TestMethod]
	public void CatalogSnapshotTracksRegistrationAndIncomingReplacement()
	{
		var original = EmitType( "LookupCatalog" );
		var replacement = EmitType( "LookupCatalog" );
		var library = new TypeLibrary();
		try
		{
			var resolver = new TypeLibraryScriptResolver( library );
			Assert.IsNull( resolver.ResolveTypeFallback( "CatalogProbe", Breen.ResolveFilter.AnyType ) );
			library.AddAssembly( original.Assembly, true );
			Assert.AreSame( original, resolver.ResolveTypeFallback( "CatalogProbe", Breen.ResolveFilter.AnyType ) );
			Assert.AreSame( original, resolver.ResolveType( "LookupFixture.CatalogProbe" ) );
			resolver.IncomingAssemblies = [replacement.Assembly];
			Assert.AreSame( replacement, resolver.ResolveTypeFallback( "CatalogProbe", Breen.ResolveFilter.AnyType ) );
			Assert.AreSame( replacement, resolver.ResolveType( "LookupFixture.CatalogProbe" ) );
			resolver.IncomingAssemblies = [];
			Assert.AreSame( original, resolver.ResolveTypeFallback( "CatalogProbe", Breen.ResolveFilter.AnyType ) );
			library.RemoveAssembly( original.Assembly );
			Assert.IsNull( resolver.ResolveTypeFallback( "CatalogProbe", Breen.ResolveFilter.AnyType ) );
			Assert.IsNull( resolver.ResolveType( "LookupFixture.CatalogProbe" ) );
			library.AddAssembly( replacement.Assembly, true );
			Assert.AreSame( replacement, resolver.ResolveTypeFallback( "CatalogProbe", Breen.ResolveFilter.AnyType ) );
		}
		finally
		{
			library.Dispose();
		}
	}

	/// <summary>
	/// Catalog alias fallback preserves case-insensitive matching without per-candidate closures.
	/// Exact-full-name mode continues to accept aliases but reject simple names.
	/// </summary>
	[TestMethod, TestCategory( Allocations.Category )]
	public void NameMatchingDoesNotAllocate()
	{
		var type = EmitType( "LookupAliases", aliases: true );
		var library = new TypeLibrary();
		try
		{
			library.AddAssembly( type.Assembly, true );
			var description = library.GetType( type );
			Assert.IsTrue( description.IsNamed( "AlTeRnAtE", exactFullName: true ) );
			Assert.IsFalse( description.IsNamed( "CatalogProbe", exactFullName: true ) );
			var resolver = new TypeLibraryScriptResolver( library );
			Assert.AreSame( type, resolver.ResolveType( "ALTERNATE" ) );
			Assert.AreSame( type.GetNestedType( "Nested" ), resolver.ResolveTypeFallback( "ALTERNATE.Nested", Breen.ResolveFilter.AnyType ) );
			Assert.IsNull( resolver.ResolveTypeFallback( "Missing.ALTERNATE.Nested", Breen.ResolveFilter.AnyType ) );
			description.Aliases[0] = "Renamed";
			Assert.IsNull( resolver.ResolveType( "ALTERNATE" ) );
			Assert.AreSame( type, resolver.ResolveType( "Renamed" ) );
			Assert.AreSame( type.GetNestedType( "Nested" ), resolver.ResolveTypeFallback( "Renamed.Nested", Breen.ResolveFilter.AnyType ) );
			description.Aliases[0] = "Alternate";
			int matches = 0;
			Allocations.AssertSettles( "Catalog name matching", () =>
			{
				matches = (description.IsNamed( "CatalogProbe" ) ? 1 : 0)
					+ (description.IsNamed( "lookupfixture.catalogprobe", exactFullName: true ) ? 1 : 0)
					+ (description.IsNamed( "alternate", exactFullName: true ) ? 1 : 0)
					+ (description.IsNamed( "Missing" ) ? 1 : 0);
			} );
			Assert.AreEqual( 3, matches );
		}
		finally
		{
			library.Dispose();
		}
	}

	private static Type EmitType( string assemblyName, bool aliases = false )
	{
		var assembly = AssemblyBuilder.DefineDynamicAssembly( new AssemblyName( assemblyName ), AssemblyBuilderAccess.RunAndCollect );
		var type = assembly.DefineDynamicModule( "Types" ).DefineType( "LookupFixture.CatalogProbe", TypeAttributes.Public );
		if ( aliases )
		{
			type.SetCustomAttribute( new CustomAttributeBuilder( typeof( AliasAttribute ).GetConstructor( [typeof( string[] )] ),
				[new[] { "Alternate" }] ) );
			type.DefineNestedType( "Nested", TypeAttributes.NestedPublic ).CreateType();
		}
		return type.CreateType();
	}
}
