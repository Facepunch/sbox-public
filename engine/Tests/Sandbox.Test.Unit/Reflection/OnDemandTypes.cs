namespace ReflectionTests;

[TestClass]
public class OnDemandTypesTest
{
	class Control
	{
		[Title( "Inherited value" )]
		public int Value { get; set; }
	}

	class DerivedControl : Control;
	class UnusedControl : Control;

	[TestMethod]
	public void RegistersOnlyConstructedControlsAndTheirBases()
	{
		var library = new Sandbox.Internal.TypeLibrary( typeof( Control ) );
		try
		{
			library.RegisterOnDemand( typeof( DerivedControl ) );
			library.RegisterOnDemand( typeof( string ) );
			var derived = library.GetType<DerivedControl>();
			Assert.IsNotNull( derived );
			Assert.IsNull( library.GetType<UnusedControl>() );
			Assert.IsNull( library.GetType<string>() );
			Assert.AreEqual( 2, library.GetTypes().Count() );
			Assert.AreSame( library.GetType<Control>().GetProperty( nameof( Control.Value ) ), derived.GetProperty( nameof( Control.Value ) ) );
			Assert.AreEqual( "Inherited value", derived.GetProperty( nameof( Control.Value ) ).GetCustomAttribute<TitleAttribute>().Value );
			library.RegisterOnDemand( typeof( DerivedControl ) );
			Assert.AreSame( derived, library.GetType<DerivedControl>() );
		}
		finally { library.Dispose(); }
	}

	[TestMethod]
	public void OrdinaryLibrariesStillRequireExplicitRegistration()
	{
		var library = new Sandbox.Internal.TypeLibrary();
		try
		{
			library.RegisterOnDemand( typeof( DerivedControl ) );
			Assert.IsNull( library.GetType<DerivedControl>() );
		}
		finally { library.Dispose(); }
	}
}
