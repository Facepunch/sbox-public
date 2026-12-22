using Sandbox.Internal;

namespace ReflectionTests;

[TestClass]
public class MetadataDefinitionsTest
{
	class Base<T>
	{
		public T Value { get; set; }
		public void Method( int value ) { }
		public void Method( string value ) { }
	}

	class Derived : Base<int>;

	[TestMethod]
	public void DefinitionIdentityIgnoresReflectedTypeAndGenericArguments()
	{
		var comparer = MetadataDefinitionComparer.Instance;
		var open = typeof( Base<> ).GetProperty( nameof( Base<int>.Value ) );
		var closed = typeof( Base<int> ).GetProperty( nameof( Base<int>.Value ) );
		var inherited = typeof( Derived ).GetProperty( nameof( Base<int>.Value ) );
		Assert.IsTrue( comparer.Equals( open, closed ) );
		Assert.IsTrue( comparer.Equals( closed, inherited ) );
		Assert.AreEqual( comparer.GetHashCode( open ), comparer.GetHashCode( inherited ) );
		var overloads = typeof( Derived ).GetMethods().Where( x => x.Name == "Method" ).ToArray();
		Assert.AreEqual( 2, overloads.Length );
		Assert.IsFalse( comparer.Equals( overloads[0], overloads[1] ) );
	}
}
