using Sandbox;

namespace ReflectionTests;

/// <summary>
/// [Change] callbacks declared on a generic base class run on the constructed type.
/// </summary>
[TestClass]
public class ChangeCallbackTests
{
	public abstract class GenericBase<T>
	{
		public static class Nested
		{
			public static T Shared { get; set; }
		}
		public T Value { get; set; }
		public T OldValue;
		public T NewValue;

		void OnValueChanged( T oldValue, T newValue )
		{
			OldValue = oldValue;
			NewValue = newValue;
		}
	}

	public sealed class IntDerived : GenericBase<int>;

	[TestMethod]
	public void CallbackOnGenericBaseRuns()
	{
		var target = new IntDerived { Value = 1 };
		var property = Game.TypeLibrary.GetType( typeof( GenericBase<> ) ).GetProperty( nameof( GenericBase<int>.Value ) );

		ChangeCallback.OnPropertySet( new WrappedPropertySet<int>
		{
			Value = 2,
			Object = target,
			Setter = v => target.Value = v,
			Getter = () => target.Value,
			PropertyName = property.Name,
			MemberIdent = property.Identity,
			Attributes = [new ChangeAttribute()],
		} );

		Assert.AreEqual( 2, target.Value );
		Assert.AreEqual( 1, target.OldValue );
		Assert.AreEqual( 2, target.NewValue );
	}

	/// <summary>
	/// A static property has no instance to find the constructed type from, but still has to be set.
	/// </summary>
	[TestMethod]
	public void StaticPropertyNestedInGenericTypeIsSet()
	{
		var property = Game.TypeLibrary.GetType( typeof( GenericBase<>.Nested ) ).Members.Single( x => x.Name == nameof( GenericBase<int>.Nested.Shared ) );

		ChangeCallback.OnPropertySet( new WrappedPropertySet<int>
		{
			Value = 2,
			IsStatic = true,
			Setter = v => GenericBase<int>.Nested.Shared = v,
			Getter = () => GenericBase<int>.Nested.Shared,
			PropertyName = property.Name,
			MemberIdent = property.Identity,
			Attributes = [new ChangeAttribute()],
		} );

		Assert.AreEqual( 2, GenericBase<int>.Nested.Shared );
	}
}
