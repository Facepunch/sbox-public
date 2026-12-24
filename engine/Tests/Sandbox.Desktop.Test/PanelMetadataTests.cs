using Microsoft.VisualStudio.TestTools.UnitTesting;
using Sandbox;
using Sandbox.Internal;
using Sandbox.UI;
using Sandbox.Rendering;
using System;
using System.Linq;

namespace DesktopTests;

[TestClass, DoNotParallelize]
public partial class PanelMetadataTests
{
	sealed class Context( bool dynamicTypes ) : IUIContext, IDisposable
	{
		readonly TypeLibrary library = dynamicTypes ? new TypeLibrary( typeof( Panel ) ) : null;
		public TypeLibrary TypeLibrary => library ?? throw new Exception( "Compiled panels must not access TypeLibrary." );
		public void Dispose() { library?.Dispose(); FileMount.Dispose(); }
		public BaseFileSystem FileMount { get; } = new MemoryFileSystem();
		public UISystem UISystem { get; } = new();
	}

	Context context;
	Func<IUIContext> previousCurrent, previousGame, previousMenu;
	Func<string, PaintCommandList> previousCommands;

	[TestInitialize]
	public void Initialize()
	{
		Assert.IsFalse( UIContext.DynamicTypeLibrary );
		ThreadSafe.MarkMainThread();
		(previousCurrent, previousGame, previousMenu) = (UIContext.GetCurrent, UIContext.GetGame, UIContext.GetMenu);
		previousCommands = UIHost.CreateCommands;
		// Metadata tests never draw and must not depend on a GPU test installing a renderer first.
		UIHost.CreateCommands = _ => null;
		context = new( false );
		UIContext.GetCurrent = UIContext.GetGame = UIContext.GetMenu = () => context;
	}

	[TestCleanup]
	public void Cleanup()
	{
		(UIContext.GetCurrent, UIContext.GetGame, UIContext.GetMenu) = (previousCurrent, previousGame, previousMenu);
		UIHost.CreateCommands = previousCommands;
		context?.Dispose();
		AppContext.SetSwitch( "Sandbox.UI.DynamicTypeLibrary", false );
	}

	void UseTypeLibrary( bool enabled )
	{
		context.Dispose();
		AppContext.SetSwitch( "Sandbox.UI.DynamicTypeLibrary", enabled );
		context = new( enabled );
	}

	public partial class Events : Panel
	{
		public int Count { get; set; }
		public PanelEvent Received { get; private set; }
		[PanelEvent] void IncrementEvent() => Count++;
		[PanelEvent( "amount" )] bool Amount( int amount ) { Count += amount; return false; }
		[PanelEvent( "receive" )] bool Receive( PanelEvent e ) { Received = e; return false; }
		[PanelEvent( "inherited" )] protected virtual void Inherited() => Count += 10;
		public void Reinitialize() => InitializeEvents();
	}

	public partial class DerivedEvents : Events
	{
		[PanelEvent( "inherited" )]
		protected override void Inherited() => Count += 100;
	}
	public partial class UnattributedOverride : Events
	{
		protected override void Inherited() => Count += 100;
	}
	public partial class ThrowingEvents : Panel
	{
		[PanelEvent( "throw" )] void Throw() => throw new InvalidOperationException( "handler failed" );
	}

	public partial class PrivateBase : Panel
	{
		public int Count;
		[PanelEvent( "private" )] void PrivateEvent() => Count++;
	}
	public partial class PrivateDerived : PrivateBase;

	public partial class Overloads : Panel
	{
		public System.Collections.Generic.List<string> Calls { get; } = new();
		[PanelEvent( "number" )] protected void Handle( int value ) => Calls.Add( $"base-int:{value}" );
		[PanelEvent( "base-word" )] protected void Handle( string value ) => Calls.Add( $"base-string:{value}" );
		[PanelEvent( "original" )] protected virtual void Renamed() => Calls.Add( "base-virtual" );
	}
	public partial class HiddenOverloads : Overloads
	{
		[PanelEvent( "word" )] protected new void Handle( string value ) => Calls.Add( $"derived-string:{value}" );
		[PanelEvent( "renamed" )] protected override void Renamed() => Calls.Add( "derived-virtual" );
	}
	public partial class IndirectOverloads : HiddenOverloads;
	public partial class OrderedEvents : Panel
	{
		public string Calls { get; private set; } = "";
		[PanelEvent( "ordered" ), SourceLocation( "Order.cs", 20 )] protected void Second() => Calls += "second;";
		[PanelEvent( "ordered" ), SourceLocation( "Order.cs", 10 )] protected void First() => Calls += "first;";
		[PanelEvent] void IEvent() => Calls += "culture;";
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void EventOrderingAndNamesMatchTheGameMetadata( bool dynamicTypes )
	{
		UseTypeLibrary( dynamicTypes );
		var previous = System.Globalization.CultureInfo.CurrentCulture;
		try
		{
			System.Globalization.CultureInfo.CurrentCulture = new( "tr-TR" );
			var panel = new OrderedEvents();
			panel.DispatchEventImmediate( new PanelEvent( "ordered", panel ) );
			panel.DispatchEventImmediate( new PanelEvent( "I".ToLower(), panel ) );
			Assert.AreEqual( "first;second;culture;", panel.Calls );
			panel.Delete( true );
		}
		finally { System.Globalization.CultureInfo.CurrentCulture = previous; }
	}

	[TestMethod]
	public void GeneratedOverloadsAndHiddenHandlersMatchTheGameCatalog()
	{
		string Run( bool dynamicTypes )
		{
			UseTypeLibrary( dynamicTypes );
			var panel = new IndirectOverloads();
			try
			{
				foreach ( var name in new[] { "number", "base-word", "word", "original", "renamed" } )
					panel.DispatchEventImmediate( new PanelEvent( name, panel ) { Value = "12" } );
				return string.Join( ",", panel.Calls );
			}
			finally { panel.Delete( true ); }
		}
		var reflected = Run( true );
		StringAssert.Contains( reflected, "base-int:12" );
		StringAssert.Contains( reflected, "derived-string:12" );
		Assert.AreEqual( reflected, Run( false ) );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void OverridesMustDeclareTheirOwnEventAttribute( bool dynamicTypes )
	{
		UseTypeLibrary( dynamicTypes );
		var panel = new UnattributedOverride();
		panel.DispatchEventImmediate( new PanelEvent( "inherited", panel ) );
		Assert.AreEqual( 0, panel.Count );
		panel.Delete( true );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void HandlerExceptionsHaveTheSameShapeAsReflection( bool dynamicTypes )
	{
		UseTypeLibrary( dynamicTypes );
		var panel = new ThrowingEvents();
		var error = Assert.ThrowsException<System.Reflection.TargetInvocationException>( () => panel.DispatchEventImmediate( new PanelEvent( "throw", panel ) ) );
		Assert.IsInstanceOfType<InvalidOperationException>( error.InnerException );
		panel.Delete( true );
	}

	class PropertyBase : Panel { public string Setting { get; set; } = "base"; }
	class PropertyDerived : PropertyBase { public new int Setting { get; set; } }

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void HiddenPropertiesAndMissingNamesAreHandledConsistently( bool dynamicTypes )
	{
		UseTypeLibrary( dynamicTypes );
		var panel = new PropertyDerived();
		panel.SetProperty( "Setting", "42" );
		panel.SetProperty( null, "ignored" );
		Assert.AreEqual( 42, panel.Setting );
		Assert.AreEqual( "base", ((PropertyBase)panel).Setting );
		Assert.IsFalse( PanelProperty.Find( panel, "Item" ).IsValid );
		panel.Delete( true );
	}

	[TestMethod]
	public void UnsupportedCompiledControlsGiveAnActionableError()
	{
		var error = Assert.ThrowsException<NotSupportedException>( () => UIContext.CreateMarkupPanel( "ProjectPicker" ) );
		StringAssert.Contains( error.Message, "ProjectPicker" );
		StringAssert.Contains( error.Message, "OpenElement<T>" );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void HotloadReinitializesHandlersWithoutDuplicatingThem( bool dynamicTypes )
	{
		UseTypeLibrary( dynamicTypes );
		var panel = new Events();
		panel.OnHotloaded();
		panel.OnHotloaded();
		panel.DispatchEventImmediate( new PanelEvent( "increment", panel ) );
		Assert.AreEqual( 1, panel.Count );
		panel.Delete( true );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void CompiledHandlersConvertValuesAndRespectPropagation( bool dynamicTypes )
	{
		UseTypeLibrary( dynamicTypes );
		var panel = new Events();
		panel.DispatchEventImmediate( new PanelEvent( "increment", panel ) );
		var amount = new PanelEvent( "amount", panel ) { Value = "4" };
		panel.DispatchEventImmediate( amount );
		Assert.AreEqual( 5, panel.Count );
		Assert.IsFalse( amount.Propagate );
		var received = new PanelEvent( "receive", panel );
		panel.DispatchEventImmediate( received );
		Assert.AreSame( received, panel.Received );
		Assert.IsTrue( received.Propagate, "The PanelEvent overload controls propagation through the event itself." );
		panel.Delete( true );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void ReinitializationReplacesAutomaticListeners( bool dynamicTypes )
	{
		UseTypeLibrary( dynamicTypes );
		var panel = new Events();
		int explicitCalls = 0;
		panel.AddEventListener( "increment", () => explicitCalls++ );
		panel.Reinitialize();
		panel.Reinitialize();
		panel.DispatchEventImmediate( new PanelEvent( "increment", panel ) );
		Assert.AreEqual( 1, panel.Count );
		Assert.AreEqual( 1, explicitCalls );
		panel.Delete( true );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void InheritedVirtualHandlersRunOnceAndPrivateHandlersStayPrivate( bool dynamicTypes )
	{
		UseTypeLibrary( dynamicTypes );
		var derived = new DerivedEvents();
		derived.DispatchEventImmediate( new PanelEvent( "inherited", derived ) );
		derived.DispatchEventImmediate( new PanelEvent( "increment", derived ) );
		Assert.AreEqual( 100, derived.Count );
		var privateDerived = new PrivateDerived();
		privateDerived.DispatchEventImmediate( new PanelEvent( "private", privateDerived ) );
		Assert.AreEqual( 0, privateDerived.Count );
		derived.Delete( true );
		privateDerived.Delete( true );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void NamedPropertiesKeepConversionCaseAndUnknownAttributes( bool dynamicTypes )
	{
		UseTypeLibrary( dynamicTypes );
		var panel = new DerivedEvents();
		panel.SetProperty( "cOuNt", "42" );
		panel.SetProperty( "data-purpose", "metadata-test" );
		Assert.AreEqual( 42, panel.Count );
		Assert.AreEqual( "metadata-test", panel.GetAttribute( "data-purpose" ) );
		panel.SetProperty( "Count", "invalid" );
		Assert.AreEqual( 0, panel.Count, "Keep the existing string conversion's default on invalid input." );
		panel.Delete( true );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void BindingAccessesInheritedPropertiesWithoutTypeLibrary( bool dynamicTypes )
	{
		UseTypeLibrary( dynamicTypes );
		var root = new Panel();
		var tree = new PanelRenderTreeBuilder( root );
		int value = -1;
		tree.Start();
		tree.OpenElement<DerivedEvents>( 0 );
		tree.AddBind( 1, "count", () => value, v => value = v );
		tree.CloseElement();
		tree.Finish();
		var child = root.Children.OfType<DerivedEvents>().Single();
		Assert.AreEqual( -1, child.Count );
		value = 17;
		tree.UpdateBinds();
		Assert.AreEqual( 17, child.Count );
		child.Count = 29;
		tree.UpdateBinds();
		Assert.AreEqual( 29, value );
		root.Delete( true );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void PlainRazorTextDoesNotNeedDynamicTypeDiscovery( bool dynamicTypes )
	{
		UseTypeLibrary( dynamicTypes );
		var root = new Panel();
		var tree = new PanelRenderTreeBuilder( root );
		tree.Start();
		tree.OpenElement( 0, "div" );
		tree.AddContent( 1, "Compiled text" );
		tree.CloseElement();
		tree.Finish();
		Assert.AreEqual( "Compiled text", root.Descendants.OfType<Label>().Single().Text );
		root.Delete( true );
	}

	[StyleSheet.Inline( "compiled-metadata-base", "div { color: red; }" )]
	class StyledBase : Panel;
	class StyledMiddle : StyledBase;
	[StyleSheet( "own.scss" ), ClassFileLocation( "/compiled-metadata/Control.cs" )]
	class StyledLeaf : StyledMiddle;
	[ClassFileLocation( "/compiled-metadata/Auto.cs" ), ClassFileLocation( "/compiled-metadata/Auto.Longer.cs" )]
	class AutoStyled : Panel;

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void StylesKeepInheritedInlineAndOwnRelativeAndAutomaticSheets( bool dynamicTypes )
	{
		UseTypeLibrary( dynamicTypes );
		context.FileMount.CreateDirectory( "/compiled-metadata" );
		context.FileMount.WriteAllText( "/compiled-metadata/own.scss", "div { color: blue; }" );
		context.FileMount.WriteAllText( "/compiled-metadata/Auto.cs.scss", "div { color: green; }" );
		var leaf = new StyledLeaf();
		Assert.IsTrue( leaf.StyleSheet.List.Any( s => s.FileName == "inline:compiled-metadata-base" ) );
		Assert.IsTrue( leaf.StyleSheet.List.Any( s => s.FileName == "/compiled-metadata/own.scss" ) );
		var automatic = new AutoStyled();
		Assert.IsTrue( automatic.StyleSheet.List.Any( s => s.FileName == "/compiled-metadata/auto.cs.scss" ) );
		leaf.Delete( true );
		automatic.Delete( true );
	}
}
