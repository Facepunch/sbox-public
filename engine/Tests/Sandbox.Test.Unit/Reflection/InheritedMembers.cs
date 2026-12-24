namespace ReflectionTests;

/// <summary>
/// Verifies how the type library exposes members inherited by a derived class.
/// </summary>
[TestClass]
public class InheritedMembersTest
{
	/// <summary>
	/// A derived type's description shares immutable inherited <see cref="MemberDescription"/> instances directly
	/// with the base type's description instead of allocating per-subclass wrappers.
	/// </summary>
	[TestMethod]
	public void InheritedMembersAreSharedWithTheBaseType()
	{
		var assembly = GetType().Assembly;
		var tl = new Sandbox.Internal.TypeLibrary();
		tl.AddAssembly( assembly, false );

		try
		{
			var baseType = tl.GetType<InheritedMembersBase>();
			var derived = tl.GetType<InheritedMembersDerived>();

			var baseProperty = baseType.GetProperty( nameof( InheritedMembersBase.BaseValue ) );
			var property = derived.GetProperty( nameof( InheritedMembersBase.BaseValue ) );
			Assert.AreSame( baseProperty, property );
			Assert.AreSame( baseProperty.Attributes, property.Attributes );

			var baseMethod = baseType.GetMethod( nameof( InheritedMembersBase.BaseMethod ) );
			var method = derived.GetMethod( nameof( InheritedMembersBase.BaseMethod ) );
			Assert.AreSame( baseMethod, method );
			Assert.AreSame( baseMethod.Attributes, method.Attributes );

			var baseField = baseType.Fields.Single( x => x.Name == nameof( InheritedMembersBase.BaseField ) );
			var field = derived.Fields.Single( x => x.Name == nameof( InheritedMembersBase.BaseField ) );
			Assert.AreSame( baseField, field );
			Assert.AreSame( baseField.Attributes, field.Attributes );

			var visibleProperty = derived.Properties.Single( x => x.Name == nameof( InheritedMembersDerived.HiddenValue ) );
			Assert.AreSame( derived, visibleProperty.TypeDescription );

			var baseIndexer = baseType.Properties.Single( x => x.IsIndexer );
			Assert.AreEqual( 2, derived.Properties.Count( x => x.IsIndexer ) );
			Assert.IsTrue( derived.Properties.Contains( baseIndexer ) );

			var baseMember = tl.GetMemberByIdent( baseProperty.Identity );
			Assert.AreSame( baseProperty, baseMember );
		}
		finally
		{
			tl.RemoveAssembly( assembly );
		}
	}

	class EventBase
	{
		public event System.Action Inherited;
		public virtual event System.Action Overridden;
		event System.Action Hidden;

		public void Raise()
		{
			Inherited?.Invoke();
			Overridden?.Invoke();
			Hidden?.Invoke();
		}
	}

	class EventDerived : EventBase
	{
		public override event System.Action Overridden;

		public void RaiseOverride() => Overridden?.Invoke();
	}

	class EventGrandchild : EventDerived;

	class GenericEventBase<T>
	{
		public event System.Action<T> Changed;

		public void Raise( T value ) => Changed?.Invoke( value );
	}

	class ClosedEventDerived : GenericEventBase<int>;
	class ClosedEventGrandchild : ClosedEventDerived;

	/// <summary>
	/// Derived types expose the events they inherit once each, whether or not the base is generic.
	/// Private events stay with the type that declares them.
	/// </summary>
	[TestMethod]
	public void InheritedEventsAreExposedOnDerivedTypes()
	{
		var tl = new Sandbox.Internal.TypeLibrary();

		try
		{
			tl.AddTypes( [typeof( EventBase ), typeof( EventDerived ), typeof( EventGrandchild ),
				typeof( GenericEventBase<> ), typeof( ClosedEventDerived ), typeof( ClosedEventGrandchild )], true );

			int Count( System.Type type, string name ) => tl.GetType( type ).Fields.Count( x => x.Name == name );

			Assert.AreEqual( 1, Count( typeof( EventBase ), "Inherited" ) );
			Assert.AreEqual( 1, Count( typeof( EventBase ), "Hidden" ) );
			Assert.AreEqual( 1, Count( typeof( GenericEventBase<> ), "Changed" ) );

			foreach ( var type in new[] { typeof( EventDerived ), typeof( EventGrandchild ) } )
			{
				Assert.AreEqual( 1, Count( type, "Inherited" ), type.Name );
				Assert.AreEqual( 1, Count( type, "Overridden" ), type.Name );
				Assert.AreEqual( 0, Count( type, "Hidden" ), type.Name );

				var overridden = tl.GetType( type ).Fields.Single( x => x.Name == "Overridden" );
				Assert.AreSame( tl.GetType<EventDerived>(), overridden.TypeDescription, type.Name );
			}

			foreach ( var type in new[] { typeof( ClosedEventDerived ), typeof( ClosedEventGrandchild ) } )
			{
				Assert.AreEqual( 1, Count( type, "Changed" ), type.Name );
				Assert.AreEqual( typeof( System.Action<int> ), tl.GetType( type ).Fields.Single( x => x.Name == "Changed" ).FieldType );
			}
		}
		finally
		{
			tl.Dispose();
		}
	}
}

/// <summary>
/// Declares members that a derived description can share, hide or overload.
/// </summary>
[Expose]
public class InheritedMembersBase
{
	/// <summary>
	/// Provides an ordinary inherited property.
	/// </summary>
	[Title( "Base value" )]
	public int BaseValue { get; set; }

	/// <summary>
	/// Provides an ordinary inherited field.
	/// </summary>
	[Title( "Base field" )]
	public int BaseField;

	/// <summary>
	/// Returns the value of the inherited property.
	/// </summary>
	[Title( "Base method" )]
	public int BaseMethod() => BaseValue;

	/// <summary>
	/// Provides a property hidden by a matching declaration in the derived class.
	/// </summary>
	public int HiddenValue { get; set; }

	/// <summary>
	/// Provides the inherited overload of the indexer.
	/// </summary>
	public int this[int index] => index;
}

/// <summary>
/// Hides a base property and adds an indexer with a different signature.
/// </summary>
[Expose]
public class InheritedMembersDerived : InheritedMembersBase
{
	/// <summary>
	/// Provides a property declared only on the derived class.
	/// </summary>
	public int DerivedValue { get; set; }

	/// <summary>
	/// Hides the base property without overriding either accessor.
	/// </summary>
	public new int HiddenValue { get; set; }

	/// <summary>
	/// Provides a second overload while retaining the inherited integer indexer.
	/// </summary>
	public int this[string key] => key.Length;
}
