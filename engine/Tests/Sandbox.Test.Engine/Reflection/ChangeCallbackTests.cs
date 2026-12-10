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
			PropertyName = property.Name,
			MemberIdent = property.Identity,
			Attributes = [new ChangeAttribute()],
		} );

		Assert.AreEqual( 2, target.Value );
		Assert.AreEqual( 1, target.OldValue );
		Assert.AreEqual( 2, target.NewValue );
	}
}
