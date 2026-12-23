using System;
using System.IO;
using System.Linq;
using Facepunch.InteropGen;
using Facepunch.InteropGen.Parsers;

namespace Sandbox.Test.Tools.InteropGen;

/// <summary>
/// Regression tests for InteropGen parser, resolver, mangler, logger, and emitter bug fixes.
/// </summary>
[TestClass]
public class CodegenRegressionTests
{
	private static Definition Parse( string text )
	{
		var definition = new Definition
		{
			Ident = "test",
			NativeDll = "test.dll",
			ManagedNamespace = "Managed.Test",
			ExceptionHandlerName = "Sandbox.Interop.BindingException",
			Filename = "test.def",
			SaveFileCppH = "interop.test.h",
			SaveFileCpp = "interop.test.cpp",
			SaveFileCs = "Interop.Test.cs",
			Root = new DirectoryInfo( Path.GetTempPath() )
		};
		new GlobalParser( new InteropPipeline() ).Parse( definition, text, "test.def" );
		TypeResolver.Resolve( definition );
		new Mangler().Mangle( definition.Classes );
		return definition;
	}

	/// <summary>
	/// Checks whitespace and qualified native struct names in interop definitions.
	/// </summary>
	[TestMethod]
	public void ParsesMultipleSpacesAndScopedNativeStructs()
	{
		var def = Parse( """
			native  struct  Foo::Bar  as  Managed.Bar;
			native  class  Base  as  Native.Base
			{
			}
			native  class  Derived  as  Native.Derived  :  Base
			{
				void Use( Foo::Bar value );
			}
			""" );

		var s = def.Structs.Single();
		Assert.AreEqual( "Foo", s.NativeNamespace );
		Assert.AreEqual( "Bar", s.NativeName );
		Assert.AreEqual( "Foo::Bar", s.NativeNameWithNamespace );
		Assert.AreEqual( "Managed.Bar", s.ManagedNameWithNamespace );

		var derived = def.Classes.Single( c => c.ManagedName == "Derived" );
		Assert.AreEqual( "Base", derived.BaseClass?.ManagedName );
	}

	/// <summary>
	/// Checks Qt, string token, and explicit cast conversions in generated calls.
	/// </summary>
	[TestMethod]
	public void QtAndStringTokenConversionsAreConsistent()
	{
		var colorReturn = new ArgQColor().ReturnWrapCall( "self->GetColor()", Side.Native );
		StringAssert.Contains( colorReturn, "Color( __r.red(), __r.green(), __r.blue(), __r.alpha() )" );

		Assert.AreEqual( "Sandbox.Interop.GetString( value )", new ArgQIcon().FromInterop( Side.Managed, "value" ) );
		Assert.AreEqual( "value", new ArgStringToken().FromInterop( Side.Managed, "value" ) );
		Assert.AreEqual( "(IntPtr)_str_custom", new ArgQString { Name = "original" }.ToInterop( Side.Managed, "custom" ) );

		var castReturn = Arg.Parse( "CastTo[int] int", ArgRole.Return );
		Assert.AreEqual( "return /*CastTo*/ (int) (self->Get());", castReturn.ReturnWrapCall( "self->Get()", Side.Native ) );
	}

	/// <summary>
	/// Checks that derived classes use the handle index declared by their ancestor.
	/// </summary>
	[TestMethod]
	public void TransitiveChildHandleTypeUsesBaseHandleIndex()
	{
		var def = Parse( """
			[Handle:Sandbox.BaseHandle]
			native class CBase as Native.CBase
			{
			}
			native class CMiddle as Native.CMiddle : CBase
			{
			}
			native class CLeaf as Native.CLeaf : CMiddle
			{
			}
			native static class Factory as Native.Factory
			{
				CLeaf GetLeaf();
			}
			""" );

		var leaf = def.Classes.Single( c => c.ManagedName == "CLeaf" );
		Assert.IsTrue( leaf.IsChildHandleType );
		Assert.AreEqual( "Sandbox.BaseHandle", leaf.EffectiveHandleIndex );

		var getLeaf = def.Classes.Single( c => c.ManagedName == "Factory" ).Functions.Single();
		Assert.AreEqual( "global::Sandbox.BaseHandle", getLeaf.Return.ManagedType );
		Assert.AreEqual( "int", getLeaf.Return.DelegateType( Side.Managed, Dir.Incoming ) );
		Assert.AreEqual( "int", getLeaf.Return.DelegateType( Side.Native, Dir.Outgoing ) );
		Assert.AreEqual( "Sandbox.HandleIndex.Get<Sandbox.BaseHandle>( call )", getLeaf.Return.FromInterop( Side.Managed, "call" ) );
	}

	/// <summary>
	/// Checks that static variable bindings omit the instance parameter.
	/// </summary>
	[TestMethod]
	public void StaticVariableBindingOmitsSelfPointer()
	{
		var def = Parse( """
			native class Globals as Native.Globals
			{
				static int Counter;
			}
			""" );

		var writer = new ManagedWriter( def, def.SaveFileCs );
		writer.Generate();
		string cs = writer.ToString();

		StringAssert.Contains( cs, "delegate* unmanaged[SuppressGCTransition]<int> Get__" );
		StringAssert.Contains( cs, "delegate* unmanaged[SuppressGCTransition]<int, void> Set__" );
		StringAssert.Contains( cs, "= (delegate* unmanaged[SuppressGCTransition]<int>)( nativeFunctions[" );
		StringAssert.Contains( cs, "= (delegate* unmanaged[SuppressGCTransition]<int, void>)( nativeFunctions[" );
		Assert.IsFalse( cs.Contains( "(delegate* unmanaged[SuppressGCTransition]<IntPtr, int>)" ) );
	}

	/// <summary>
	/// Checks generated access to static methods and instance variables on resource handles.
	/// </summary>
	[TestMethod]
	public void ResourceHandleStaticMethodAndVariableThunksGenerateValidCode()
	{
		var def = Parse( """
			[ResourceHandle:HThing]
			native class CThing as Native.CThing
			{
				static int GlobalCount();
				int m_nValue;
			}
			""" );

		var writer = new NativeWriter( def, def.SaveFileCpp );
		writer.Generate();
		string cpp = writer.ToString();

		int staticStart = cpp.IndexOf( "CThing_GlobalCount(", StringComparison.Ordinal );
		Assert.IsTrue( staticStart >= 0 );
		int staticEnd = cpp.IndexOf( "CALL_FROM_MANAGED_END();", staticStart, StringComparison.Ordinal );
		string staticBody = cpp[staticStart..staticEnd];
		Assert.IsFalse( staticBody.Contains( "self" ), "Static method on ResourceHandle must not reference self." );

		int varGetStart = cpp.IndexOf( "_Get__CThing_m_nValue(", StringComparison.Ordinal );
		Assert.IsTrue( varGetStart >= 0 );
		int varGetEnd = cpp.IndexOf( "_Set__CThing_m_nValue(", varGetStart, StringComparison.Ordinal );
		string varGetBody = cpp[varGetStart..varGetEnd];
		StringAssert.Contains( varGetBody, "CALL_FROM_MANAGED_START();" );
		StringAssert.Contains( varGetBody, "HThingStrong* __handle = (HThingStrong*)self;" );
		StringAssert.Contains( varGetBody, "CALL_FROM_MANAGED_END_NOGC();" );
	}

	/// <summary>
	/// A crash in a function called without a GC transition must not call back into managed code, which ends the process
	/// before the crash is reported.
	/// </summary>
	[TestMethod]
	public void OnlyFunctionsWithAGcTransitionAskForTheManagedStack()
	{
		var def = Parse( """
			native static class Things as Native.Things
			{
				void Ordinary();
				[nogc]
				void Quick();
			}
			""" );

		var writer = new NativeWriter( def, def.SaveFileCpp );
		writer.Generate();
		string cpp = writer.ToString();

		Assert.AreEqual( "CALL_FROM_MANAGED_END();", EndOf( "Things_Ordinary(" ) );
		Assert.AreEqual( "CALL_FROM_MANAGED_END_NOGC();", EndOf( "Things_Quick(" ) );

		string EndOf( string function )
		{
			int start = cpp.IndexOf( "CALL_FROM_MANAGED_END", cpp.IndexOf( function, StringComparison.Ordinal ), StringComparison.Ordinal );
			return cpp[start..(cpp.IndexOf( ';', start ) + 1)];
		}
	}

	/// <summary>
	/// Checks the disposal contract for wrappers around shared native pointers.
	/// </summary>
	[TestMethod]
	public void SharedDataPointerRequiresDisposeAndSuppressesFinalize()
	{
		Assert.ThrowsException<FormatException>( () => Parse( """
			[SharedDataPointer]
			native class BadPtr as Native.BadPtr
			{
				int Size();
			}
			""" ) );

		var def = Parse( """
			[SharedDataPointer]
			native class GoodPtr as Native.GoodPtr
			{
				void Dispose(); [delete]
			}
			""" );

		var writer = new ManagedWriter( def, def.SaveFileCs );
		writer.Generate();
		StringAssert.Contains( writer.ToString(), "GC.SuppressFinalize( this );" );
	}

	/// <summary>
	/// Checks that generated bindings serialize initialization and release native pointers during cleanup.
	/// </summary>
	[TestMethod]
	public void NativeInteropFreeClearsPointersAndUsesLock()
	{
		var def = Parse( """
			native static class Api as Native.Api
			{
				void Ping();
			}
			native class Base as Native.Base
			{
			}
			native class Cursor as Native.Cursor : Base
			{
				void Dispose();
				int Position;
			}
			""" );

		var writer = new ManagedWriter( def, def.SaveFileCs );
		writer.Generate();
		string cs = writer.ToString();

		StringAssert.Contains( cs, "lock ( _initLock )" );
		StringAssert.Contains( cs, "static void ClearNativeFunctions()" );
		StringAssert.Contains( cs, "Native.Api.__N.Api_Ping = null;" );
		StringAssert.Contains( cs, "NativeLibrary.Free( nativeDll );" );

		foreach ( var slot in new[] { "Api_Ping", "Cursor_Dispose", "Get__Cursor_Position", "Set__Cursor_Position", "To_Base_From_Cursor", "From_Base_To_Cursor" } )
		{
			StringAssert.Contains( cs, $"if ( __N.{slot} == null ) Sandbox.Interop.ThrowNullFunctionPointer();" );
		}
	}

	/// <summary>
	/// Checks that short generated identifiers exclude namespace separators.
	/// </summary>
	[TestMethod]
	public void ManglerStripsDotsFromShortIdentifiers()
	{
		var c = new Class { NativeNamespace = "A.B", NativeName = "Foo", ManagedName = "Foo" };
		var f = Function.Parse( "void Run();" );
		f.Class = c;
		c.Functions.Add( f );

		new Mangler().Mangle( [c] );
		Assert.IsFalse( f.MangledName.Contains( '.' ), $"Unexpected dot in mangled name: {f.MangledName}" );
	}

	/// <summary>
	/// Checks that completing a log group restores the indentation level.
	/// </summary>
	[TestMethod]
	public void LogGroupDoesNotLeaveNegativeIndentation()
	{
		var previousSink = Log.Sink;
		Log.Sink = _ => { };
		try
		{
			using ( Log.Group( ConsoleColor.Green, "test.def" ) )
			{
				Log.Completion( "ok", true );
			}

			Assert.AreEqual( 0, Log.Indentation );
		}
		finally
		{
			Log.Sink = previousSink;
		}
	}
}
