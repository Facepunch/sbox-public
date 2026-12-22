using Sandbox.UI;
using System;
using System.Collections;
using System.Reflection;
using System.Reflection.Emit;

namespace UITests;

[TestClass]
[DoNotParallelize]
public class InlineStyleSheetCacheTests
{
	[TestMethod]
	public void ClosingGameForgetsControlsConstructedWithGameTypes()
	{
		var package = AssemblyBuilder.DefineDynamicAssembly( new AssemblyName( "PanelPackage" ), AssemblyBuilderAccess.RunAndCollect );
		var option = package.DefineDynamicModule( "Main" ).DefineType( "GameOption", TypeAttributes.Public ).CreateType();
		var control = typeof( TreeView<> ).MakeGenericType( option );
		Assert.IsFalse( control.Assembly.IsCollectible );
		Assert.IsTrue( control.IsCollectible );

		const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
		var lookup = typeof( Panel ).GetMethod( "InlineStyleSheetsFor", flags );
		var cache = (IDictionary)typeof( Panel ).GetField( "inlineStyleSheets", flags ).GetValue( null );
		lookup.Invoke( null, [control] );
		lookup.Invoke( null, [typeof( TreeView<string> )] );
		Assert.IsTrue( cache.Contains( control ) );

		Panel.ForgetPackageInlineStyleSheets();
		Assert.IsFalse( cache.Contains( control ) );
		Assert.IsTrue( cache.Contains( typeof( TreeView<string> ) ) );
	}
}
