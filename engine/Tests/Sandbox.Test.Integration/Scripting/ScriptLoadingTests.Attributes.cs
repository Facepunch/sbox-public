using System;
using System.Linq;
using Sandbox.Internal;
using System.Reflection;

namespace ScriptingTests;

/// <summary>
/// Checks attribute binding and metadata publication when loading named script files.
/// </summary>
public partial class ScriptLoadingTests
{
	/// <summary>
	/// An addon type with the same short name as a control sheet group.
	/// </summary>
	public sealed class Group;

	/// <summary>
	/// Supplies an attribute named Group to compete with the engine's GroupAttribute.
	/// </summary>
	public static class AddonAttributes
	{
		/// <summary>
		/// An addon grouping attribute that takes the same argument as the engine attribute.
		/// </summary>
		public sealed class Group( string value ) : GroupAttribute( value );
	}

	/// <summary>
	/// Class and property metadata both use GroupAttribute when unrelated catalog types share the name Group.
	/// </summary>
	[TestMethod]
	public void NamedFilePublishesShortGroupAttributes()
	{
		Game.TypeLibrary.AddTypes( [typeof( Group ), typeof( IControlSheet.Group )], true );
		var loaded = Game.Scripting.LoadFile( "group.csx", """
			[Group("Posing")]
			class GroupProbe
			{
				[Group("Fingers")] public int Count { get; set; }
			}
			""" );
		Assert.IsTrue( loaded.Success, string.Join( "\n", loaded.Diagnostics ) );
		var type = Game.TypeLibrary.GetType( "GroupProbe" ).TargetType;
		var classGroup = CustomAttributeData.GetCustomAttributes( type ).Single( attribute => attribute.AttributeType == typeof( GroupAttribute ) );
		var propertyGroup = CustomAttributeData.GetCustomAttributes( type.GetProperty( "Count" ) ).Single( attribute => attribute.AttributeType == typeof( GroupAttribute ) );
		Assert.AreEqual( "Posing", classGroup.ConstructorArguments.Single().Value );
		Assert.AreEqual( "Fingers", propertyGroup.ConstructorArguments.Single().Value );
	}

	/// <summary>
	/// A genuine Group attribute and GroupAttribute require qualification even when ordinary Group types also exist.
	/// </summary>
	[TestMethod]
	[DataRow( "[Group(\"Posing\")] class GroupProbe {}" )]
	[DataRow( "class GroupProbe { [Group(\"Posing\")] public int Count { get; set; } }" )]
	public void NamedFileRejectsAmbiguousGroupAttributes( string source )
	{
		Game.TypeLibrary.AddTypes( [typeof( Group ), typeof( IControlSheet.Group ), typeof( AddonAttributes.Group )], true );
		var failed = Game.Scripting.LoadFile( "group.csx", source );
		Assert.IsFalse( failed.Success );
		var diagnostic = failed.Diagnostics.Single();
		Assert.AreEqual( "group.csx", diagnostic.FilePath );
		StringAssert.Contains( diagnostic.Message, "Attribute name 'Group' is ambiguous" );
		Assert.IsNull( Game.TypeLibrary.GetType( "GroupProbe" ) );
	}

	/// <summary>
	/// Script components can use ShowIf and HideIf, and the inspector follows the property they name.
	/// </summary>
	[TestMethod]
	public void ScriptPropertiesUseConditionalVisibilityAttributes()
	{
		var loaded = Game.Scripting.LoadFile( "conditional-visibility.csx", """
			public class ConditionalVisibilityProbe : Component
			{
				[Property] public bool Detailed { get; set; }
				[Property, ShowIf( "Detailed", true )] public int Detail { get; set; }
				[Property, HideIf( "Detailed", true )] public int Summary { get; set; }
			}
			""" );
		Assert.IsTrue( loaded.Success, string.Join( "\n", loaded.Diagnostics ) );

		scene = new Scene();
		using var scope = scene.Push();
		var component = scene.CreateObject().Components.Create( Game.TypeLibrary.GetType( "ConditionalVisibilityProbe" ) );
		var inspector = TypeLibrary.Editor.GetSerializedObject( component );
		var detail = inspector.GetProperty( "Detail" );
		var summary = inspector.GetProperty( "Summary" );
		Assert.IsFalse( detail.ShouldShow() );
		Assert.IsTrue( summary.ShouldShow() );

		inspector.GetProperty( "Detailed" ).SetValue( true );
		Assert.IsTrue( detail.ShouldShow() );
		Assert.IsFalse( summary.ShouldShow() );
	}

	/// <summary>
	/// Script declarations accept enum constants and named arguments in attributes, and script enums
	/// carry display attributes on the enum and its members.
	/// </summary>
	[TestMethod]
	public void ScriptAttributesAcceptEnumAndNamedArguments()
	{
		var loaded = Game.Scripting.LoadFile( "attribute-arguments.csx", """
			/// <summary>
			/// How two values combine.
			/// </summary>
			[Title( "Blend" )]
			public enum ScriptBlend
			{
				[Title( "Add them" ), Icon( "add" )] Add,
				Subtract
			}

			public class AttributeProbe : Component
			{
				[Property( Title = "Blend mode" ), Sync] public ScriptBlend Mode { get; set; }
				public int Calls;
				[Rpc.Host( NetFlags.OwnerOnly | NetFlags.Unreliable )] public void Use() { Calls++; }
			}
			""" );
		Assert.IsTrue( loaded.Success, string.Join( "\n", loaded.Diagnostics ) );

		var blend = Game.TypeLibrary.GetType( "ScriptBlend" );
		Assert.IsNotNull( blend );
		Assert.AreEqual( "Blend", blend.Title );
		Assert.AreEqual( "How two values combine.", blend.Description );
		var add = blend.TargetType.GetField( "Add" );
		Assert.AreEqual( "Add them", add.GetCustomAttributes( typeof( TitleAttribute ), false ).Cast<TitleAttribute>().Single().Value );
		Assert.AreEqual( "add", add.GetCustomAttributes( typeof( IconAttribute ), false ).Cast<IconAttribute>().Single().Value );

		var probe = Game.TypeLibrary.GetType( "AttributeProbe" );
		Assert.AreEqual( "Blend mode", probe.GetProperty( "Mode" ).Title );
		var use = probe.TargetType.GetMethod( "Use" );
		var host = use.GetCustomAttributes( typeof( Rpc.HostAttribute ), false ).Cast<Rpc.HostAttribute>().Single();
		Assert.AreEqual( NetFlags.OwnerOnly | NetFlags.Unreliable, host.Flags );

		scene = new Scene();
		using var scope = scene.Push();
		var component = new GameObject( scene ).Components.Create( probe );
		use.CreateDelegate<Action>( component )();
		Assert.AreEqual( 1, probe.TargetType.GetField( "Calls" ).GetValue( component ) );
	}
}
