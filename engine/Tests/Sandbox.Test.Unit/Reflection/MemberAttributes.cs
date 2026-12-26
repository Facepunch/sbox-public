using System;

namespace ReflectionTests;

[TestClass]
[DoNotParallelize]
public class MemberAttributesTest
{
	System.Reflection.Assembly ThisAssembly => GetType().Assembly;

	[AttributeUsage( AttributeTargets.Class, AllowMultiple = true )]
	public sealed class TypeMarkerAttribute( int value ) : Attribute
	{
		public int Value => value;
	}

	[Expose, TypeMarker( 1 ), TypeMarker( 2 )]
	public class MarkedBase { }

	[Expose, TypeMarker( 3 )]
	public class MarkedChild : MarkedBase { }

	[TestMethod]
	public void AttributeQueriesPreserveEachMatchAndRespectInheritance()
	{
		var library = new Sandbox.Internal.TypeLibrary();
		library.AddAssembly( ThisAssembly, false );
		try
		{
			var child = library.GetType<MarkedChild>();
			var own = library.GetTypesWithAttribute<TypeMarkerAttribute>( false );
			CollectionAssert.AreEqual( new[] { 3 }, own.Where( x => x.Type == child ).Select( x => x.Attribute.Value ).ToArray() );
			var all = library.GetTypesWithAttribute<TypeMarkerAttribute>();
			CollectionAssert.AreEqual( child.GetAttributes<TypeMarkerAttribute>( true ).ToArray(),
				all.Where( x => x.Type == child ).Select( x => x.Attribute ).ToArray() );
			Assert.AreEqual( 5, all.Count );
		}
		finally
		{
			library.RemoveAssembly( ThisAssembly );
		}

		Assert.AreEqual( 0, library.GetTypesWithAttribute<TypeMarkerAttribute>().Count );
	}

	[TestMethod]
	public void GetCustomAttributeMatchesOfTypeFirstOrDefault()
	{
		var tl = new Sandbox.Internal.TypeLibrary();
		tl.AddAssembly( ThisAssembly, false );

		var property = tl.GetType<ClassWithAttributedProps>().GetProperty( nameof( ClassWithAttributedProps.Marked ) );
		Assert.AreEqual( 6, property.Attributes.Length );

		AssertFirstMatch<MarkerAttribute>( property, true );
		AssertFirstMatch<DerivedMarkerAttribute>( property, true );
		AssertFirstMatch<GenericMarkerAttribute<int>>( property, true );
		AssertFirstMatch<GenericMarkerAttribute<string>>( property, true );
		AssertFirstMatch<GenericMarkerAttribute<float>>( property, false );
		AssertFirstMatch<UnusedAttribute>( property, false );
		AssertFirstMatch<Attribute>( property, true );

		tl.RemoveAssembly( ThisAssembly );
	}

	[TestMethod, TestCategory( Allocations.Category )]
	public void GetCustomAttributeDoesNotAllocate()
	{
		var tl = new Sandbox.Internal.TypeLibrary();
		tl.AddAssembly( ThisAssembly, false );

		var property = tl.GetType<ClassWithAttributedProps>().GetProperty( nameof( ClassWithAttributedProps.Marked ) );

		void Query()
		{
			for ( int i = 0; i < 100; i++ )
			{
				_ = property.GetCustomAttribute<MarkerAttribute>();
				_ = property.GetCustomAttribute<DerivedMarkerAttribute>();
				_ = property.GetCustomAttribute<GenericMarkerAttribute<int>>();
				_ = property.GetCustomAttribute<GenericMarkerAttribute<string>>();
				_ = property.GetCustomAttribute<GenericMarkerAttribute<float>>();
				_ = property.GetCustomAttribute<UnusedAttribute>();
				_ = property.GetCustomAttribute<Attribute>();
			}
		}

		Allocations.AssertSettles( "Querying a member's attributes", Query );

		foreach ( var attributes in new Attribute[][] { [null, null], [], null } )
		{
			property.Attributes = attributes;
			Allocations.AssertSettles( "Querying a member without attributes", Query );
		}

		tl.RemoveAssembly( ThisAssembly );
	}

	[TestMethod]
	public void GetCustomAttributeKeepsArrayOrder()
	{
		var tl = new Sandbox.Internal.TypeLibrary();
		tl.AddAssembly( ThisAssembly, false );

		var property = tl.GetType<ClassWithAttributedProps>().GetProperty( nameof( ClassWithAttributedProps.Marked ) );

		var other = new OtherAttribute();
		var derived = new DerivedMarkerAttribute( 1 );
		var first = new MarkerAttribute( 2 );
		var second = new MarkerAttribute( 3 );
		property.Attributes = [null, other, derived, first, second];

		Assert.AreSame( derived, AssertFirstMatch<MarkerAttribute>( property, true ) );
		Assert.AreSame( derived, AssertFirstMatch<DerivedMarkerAttribute>( property, true ) );
		Assert.AreSame( other, AssertFirstMatch<Attribute>( property, true ) );

		property.Attributes = [second, first];
		Assert.AreSame( second, AssertFirstMatch<MarkerAttribute>( property, true ) );

		property.Attributes = [null, null];
		AssertFirstMatch<Attribute>( property, false );

		property.Attributes = [];
		AssertFirstMatch<MarkerAttribute>( property, false );

		property.Attributes = null;
		AssertFirstMatch<MarkerAttribute>( property, false );

		tl.RemoveAssembly( ThisAssembly );
	}

	[TestMethod]
	public void EventDisplayInfoUsesEventAttributes()
	{
		var tl = new Sandbox.Internal.TypeLibrary();
		tl.AddAssembly( ThisAssembly, true );

		try
		{
			var target = new ClassWithAttributedEvents();
			var so = tl.GetSerializedObject( target );

			var attributed = so.GetProperty( nameof( ClassWithAttributedEvents.Attributed ) );
			Assert.AreEqual( "My Group", attributed.GroupName );
			Assert.AreEqual( "My Title", attributed.DisplayName );
			Assert.AreEqual( 5, attributed.Order );
			Assert.IsFalse( attributed.IsEditable );

			var plain = so.GetProperty( nameof( ClassWithAttributedEvents.PlainEvent ) );
			Assert.IsNull( plain.GroupName );
			Assert.AreEqual( "Plain Event", plain.DisplayName );
			Assert.IsTrue( plain.IsEditable );
		}
		finally
		{
			tl.RemoveAssembly( ThisAssembly );
		}
	}

	static T AssertFirstMatch<T>( MemberDescription member, bool expectMatch ) where T : Attribute
	{
		var expected = member.Attributes?.OfType<T>().FirstOrDefault();
		var actual = member.GetCustomAttribute<T>();

		Assert.AreSame( expected, actual );
		Assert.AreEqual( expectMatch, actual is not null );
		return actual;
	}
}

[AttributeUsage( AttributeTargets.All, AllowMultiple = true )]
public class MarkerAttribute( int value ) : Attribute
{
	public int Value { get; } = value;
}

public class DerivedMarkerAttribute( int value ) : MarkerAttribute( value );

[AttributeUsage( AttributeTargets.All, AllowMultiple = true )]
public class GenericMarkerAttribute<T> : Attribute;

public class OtherAttribute : Attribute;

public class UnusedAttribute : Attribute;

[Expose]
public class ClassWithAttributedProps
{
	[Other, Marker( 1 ), DerivedMarker( 2 ), Marker( 3 ), GenericMarker<int>, GenericMarker<string>]
	public int Marked { get; set; }
}

[Expose]
public class ClassWithAttributedEvents
{
	[Property, Group( "My Group" ), Title( "My Title" ), Order( 5 ), ReadOnly]
	public event Action Attributed = () => { };

	[Property]
	public event Action PlainEvent = () => { };
}
