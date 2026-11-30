using System;
using System.Reflection;

namespace HotloadTests;

/// <summary>
/// Breen stores a value's type tag and its reference in two fields. When the tag's type is removed, the
/// reference must not survive on its own, or Breen reads it as a type name.
/// </summary>
[TestClass]
public class ScriptValueTest : HotloadFixtureTestBase
{
	static readonly FieldInfo TagField = typeof( Breen.Value ).GetField( "type", BindingFlags.Instance | BindingFlags.NonPublic );
	static readonly FieldInfo ReferenceField = typeof( Breen.Value ).GetField( "reference", BindingFlags.Instance | BindingFlags.NonPublic );

	static object CreateValue( Type tag, object reference )
	{
		object value = default( Breen.Value );
		TagField.SetValue( value, tag );
		ReferenceField.SetValue( value, reference );
		return value;
	}

	[TestMethod]
	public async Task ValueWhoseTagTypeIsRemovedIsDropped()
	{
		using var fixture = await CreateFixtureAsync(
			"""
			-internal class DroppedBase { }
			-internal class FakeType : DroppedBase { }
			+internal class FakeType { }

			internal class ScriptValueHolder : IHotloadTestFixture
			{
				internal object Torn;
				internal object Kept;
			}
			""" );

		var instance = Activator.CreateInstance( fixture.OldAssembly.GetType( "FakeType" ), true );
		SetField( fixture.OldInstance, "Torn", CreateValue( fixture.OldAssembly.GetType( "DroppedBase" ), instance ) );
		SetField( fixture.OldInstance, "Kept", CreateValue( fixture.OldAssembly.GetType( "FakeType" ), instance ) );

		await fixture.HotloadAsync();

		var torn = GetField( fixture.Instance, "Torn" );
		Assert.IsNull( TagField.GetValue( torn ) );
		Assert.IsNull( ReferenceField.GetValue( torn ), "A reference without its tag would be read as a type" );

		var kept = GetField( fixture.Instance, "Kept" );
		var newType = fixture.Instance.GetType().Assembly.GetType( "FakeType" );
		Assert.AreSame( newType, TagField.GetValue( kept ) );
		Assert.IsInstanceOfType( ReferenceField.GetValue( kept ), newType );
	}

	static object FromBox( Type type, object box ) => typeof( Breen.Value ).GetMethod( nameof( Breen.Value.From ) ).MakeGenericMethod( type ).Invoke( null, [box] );

	/// <summary>
	/// A reloaded struct can move between inline bytes and boxed storage, or lay its fields out differently.
	/// Its value is migrated field by field through a box, not by keeping the old bytes under the new tag.
	/// </summary>
	[TestMethod]
	[DataRow( "internal struct Shape { public int A; -public int B; +public string C; }", DisplayName = "Gains a reference field" )]
	[DataRow( "internal struct Shape { public int A; -public int B; +public long C, D, E, F; }", DisplayName = "Grows past inline storage" )]
	[DataRow( "internal struct Shape { -public int A; public int B; +public int A; }", DisplayName = "Reorders its fields" )]
	[DataRow( "internal struct Shape { public int A; -public string B; +public int B; }", DisplayName = "Loses its reference field" )]
	public async Task StructValueMigratesThroughItsRepresentation( string shape )
	{
		var lines = shape.Replace( "{ ", "{\n" ).Replace( "; ", ";\n" ).Replace( "}", "\n}" );
		using var fixture = await CreateFixtureAsync( lines + """

			internal class ScriptValueHolder : IHotloadTestFixture
			{
				internal object Held;
			}
			""" );

		var oldShape = fixture.OldAssembly.GetType( "Shape" );
		var box = Activator.CreateInstance( oldShape );
		oldShape.GetField( "A" ).SetValue( box, 7 );
		SetField( fixture.OldInstance, "Held", FromBox( oldShape, box ) );

		await fixture.HotloadAsync();

		var held = (Breen.Value)GetField( fixture.Instance, "Held" );
		var newShape = fixture.Instance.GetType().Assembly.GetType( "Shape" );
		var migrated = held.ToObject();
		Assert.IsInstanceOfType( migrated, newShape );
		Assert.AreEqual( 7, newShape.GetField( "A" ).GetValue( migrated ) );
	}

	/// <summary>
	/// A struct type that doesn't change can still hold a game object hotload replaces.
	/// </summary>
	[TestMethod]
	public async Task UnchangedStructKeepsItsReferencesUpToDate()
	{
		using var fixture = await CreateFixtureAsync(
			"""
			-internal class Payload { }
			+internal class Payload { public int X; }

			internal class ScriptValueHolder : IHotloadTestFixture
			{
				internal object Held;
			}
			""" );

		var payload = Activator.CreateInstance( fixture.OldAssembly.GetType( "Payload" ), true );
		SetField( fixture.OldInstance, "Held", FromBox( typeof( ValueTuple<object> ), new ValueTuple<object>( payload ) ) );

		await fixture.HotloadAsync();

		var held = (Breen.Value)GetField( fixture.Instance, "Held" );
		var migrated = (ValueTuple<object>)held.ToObject();
		Assert.IsInstanceOfType( migrated.Item1, fixture.Instance.GetType().Assembly.GetType( "Payload" ) );
	}

	/// <summary>
	/// A static readonly field can't be reassigned, so hotload overwrites the new class's own box in place.
	/// </summary>
	[TestMethod]
	public async Task StaticReadonlyBoxIsMigratedInPlace()
	{
		using var fixture = await CreateFixtureAsync(
			"""
			-internal class DroppedBase { }
			-internal class FakeType : DroppedBase { }
			+internal class FakeType { }

			internal class ScriptValueHolder : IHotloadTestFixture
			{
				internal static readonly object Held = System.Activator.CreateInstance( System.Type.GetType( "Breen.Value, Breen" ) );
			}
			""" );

		var holder = fixture.OldAssembly.GetType( "ScriptValueHolder" );
		var oldBox = holder.GetField( "Held", BindingFlags.Static | BindingFlags.NonPublic ).GetValue( null );
		TagField.SetValue( oldBox, fixture.OldAssembly.GetType( "FakeType" ) );
		ReferenceField.SetValue( oldBox, Activator.CreateInstance( fixture.OldAssembly.GetType( "FakeType" ), true ) );

		await fixture.HotloadAsync();

		var newBox = fixture.Instance.GetType().Assembly.GetType( "ScriptValueHolder" ).GetField( "Held", BindingFlags.Static | BindingFlags.NonPublic ).GetValue( null );
		var newType = fixture.Instance.GetType().Assembly.GetType( "FakeType" );
		Assert.AreSame( newType, TagField.GetValue( newBox ) );
		Assert.IsInstanceOfType( ReferenceField.GetValue( newBox ), newType );
	}
}
