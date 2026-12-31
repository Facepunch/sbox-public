using System;

namespace SerializedObjectTests;


public partial class SerializedObjectTest
{
	private sealed class OptionalButton
	{
		internal int Calls;

		/// <summary>
		/// Records the default argument supplied by the inspector.
		/// </summary>
		[Button]
		public void Apply( int amount = 2 ) => Calls += amount;
	}

	private sealed class RequiredButton
	{
		/// <summary>
		/// Shares the button name but requires an explicit clothing argument.
		/// </summary>
		[Button]
		public void Apply( string clothing ) { }
	}

	/// <summary>
	/// A multi-selection can only invoke a button if every selected method accepts zero arguments.
	/// </summary>
	[TestMethod]
	public void InspectorButtonArguments()
	{
		var first = new OptionalButton();
		var second = new OptionalButton();
		var selection = new MultiSerializedObject();
		selection.Add( typeLibrary.GetSerializedObject( first ) );
		selection.Add( typeLibrary.GetSerializedObject( second ) );
		selection.Rebuild();

		var button = selection.GetProperty( nameof( OptionalButton.Apply ) );
		Assert.IsNull( button.RequiredParameterName );
		foreach ( var method in button.MultipleProperties )
		{
			method.Invoke();
		}
		Assert.AreEqual( 2, first.Calls );
		Assert.AreEqual( 2, second.Calls );

		var required = typeLibrary.GetSerializedObject( new RequiredButton() );
		Assert.AreEqual( "clothing", required.GetProperty( nameof( RequiredButton.Apply ) ).RequiredParameterName );
		selection.Add( required );
		selection.Rebuild();
		Assert.AreEqual( "clothing", selection.GetProperty( nameof( OptionalButton.Apply ) ).RequiredParameterName );
	}

	private sealed class ButtonBeforeOverload
	{
		internal int Calls;

		[Button]
		public void Apply() => Calls++;

		public void Apply( int amount ) => Calls += amount;
	}

	private sealed class ButtonAfterOverload
	{
		internal int Calls;

		public void Apply( int amount ) => Calls += amount;

		[Button]
		public void Apply() => Calls++;
	}

	/// <summary>
	/// A mixed selection keeps a parameterless button enabled and invokes it on every object, even if the
	/// selected types declare its overloads in opposite orders.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void InspectorButtonMatchesReorderedOverloads( bool reverseSelection )
	{
		var before = new ButtonBeforeOverload();
		var after = new ButtonAfterOverload();
		var children = new[] { typeLibrary.GetSerializedObject( before ), typeLibrary.GetSerializedObject( after ) };

		Assert.IsNull( children[0].First( x => x.Name == "Apply" ).RequiredParameterName, "The button must come first" );
		Assert.AreEqual( "amount", children[1].First( x => x.Name == "Apply" ).RequiredParameterName, "The overload must come first" );

		var selection = new MultiSerializedObject();
		foreach ( var child in reverseSelection ? Enumerable.Reverse( children ) : children )
		{
			selection.Add( child );
		}
		selection.Rebuild();

		var buttons = selection.Where( x => x.IsMethod && x.HasAttribute<ButtonAttribute>() ).ToArray();
		Assert.AreEqual( 1, buttons.Length, "The selection must show one Apply button" );
		Assert.IsNull( buttons[0].RequiredParameterName, "An unrelated overload must not disable the button" );

		foreach ( var method in buttons[0].MultipleProperties )
		{
			method.Invoke();
		}
		Assert.AreEqual( 1, before.Calls );
		Assert.AreEqual( 1, after.Calls );
	}

	private sealed class PlainMethodWithButtonOverload
	{
		internal int Calls;

		public void Apply() => Calls++;

		[Button]
		public void Apply( int amount ) => Calls += amount;
	}

	/// <summary>
	/// A button never invokes another object's matching method if that method isn't a button, and stays visible
	/// and enabled for its own object whichever was selected first.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void InspectorButtonSkipsPlainOverloads( bool reverseSelection )
	{
		var button = new ButtonBeforeOverload();
		var plain = new PlainMethodWithButtonOverload();
		var children = new[] { typeLibrary.GetSerializedObject( button ), typeLibrary.GetSerializedObject( plain ) };

		var selection = new MultiSerializedObject();
		foreach ( var child in reverseSelection ? Enumerable.Reverse( children ) : children )
		{
			selection.Add( child );
		}
		selection.Rebuild();

		// Click every button the inspector would enable.
		var buttons = selection.Where( x => x.IsMethod && x.HasAttribute<ButtonAttribute>() ).ToArray();
		foreach ( var method in buttons.Where( x => x.RequiredParameterName is null ).SelectMany( x => x.MultipleProperties ) )
		{
			method.Invoke();
		}

		Assert.AreEqual( 1, button.Calls, "The parameterless button must stay enabled for its own object" );
		Assert.AreEqual( 0, plain.Calls, "A method without [Button] must not be invoked" );
		Assert.AreEqual( 1, buttons.Count( x => x.RequiredParameterName == "amount" ), "The button that needs an argument must stay disabled" );
	}

	private sealed class OptionalBeforeRequiredButton
	{
		internal int Calls;

		[Button]
		public void Apply( int amount = 1 ) => Calls += amount;

		[Button]
		public void Apply( string value ) => Calls += 100;
	}

	private sealed class OptionalAfterRequiredButton
	{
		internal int Calls;

		[Button]
		public void Apply( string value ) => Calls += 100;

		[Button]
		public void Apply( int amount = 1 ) => Calls += amount;
	}

	/// <summary>
	/// Button overloads that take the same number of parameters are matched by parameter type, so the optional one
	/// stays enabled for every selected object and the required one stays disabled.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void InspectorButtonMatchesOverloadParameterTypes( bool reverseSelection )
	{
		var before = new OptionalBeforeRequiredButton();
		var after = new OptionalAfterRequiredButton();
		var children = new[] { typeLibrary.GetSerializedObject( before ), typeLibrary.GetSerializedObject( after ) };

		Assert.IsNull( children[0].First( x => x.Name == "Apply" ).RequiredParameterName, "The optional overload must come first" );
		Assert.AreEqual( "value", children[1].First( x => x.Name == "Apply" ).RequiredParameterName, "The required overload must come first" );

		var selection = new MultiSerializedObject();
		foreach ( var child in reverseSelection ? Enumerable.Reverse( children ) : children )
		{
			selection.Add( child );
		}
		selection.Rebuild();

		var buttons = selection.Where( x => x.IsMethod && x.HasAttribute<ButtonAttribute>() ).ToArray();
		var enabled = buttons.Where( x => x.RequiredParameterName is null ).ToArray();
		Assert.AreEqual( 1, enabled.Length, "The optional overload must stay enabled" );

		foreach ( var method in enabled[0].MultipleProperties )
		{
			method.Invoke();
		}
		Assert.AreEqual( 1, before.Calls );
		Assert.AreEqual( 1, after.Calls );

		var disabled = buttons.Where( x => x.RequiredParameterName is not null ).ToArray();
		Assert.AreEqual( 1, disabled.Length, "The required overload must stay a single disabled button" );
		Assert.AreEqual( "value", disabled[0].RequiredParameterName );
		Assert.AreEqual( 2, disabled[0].MultipleProperties.Count(), "The disabled button must cover both objects" );
	}

	[TestMethod]
	public void InvokeMethod()
	{
		var source = new MyClass();
		source.String = "Banana";
		source.Color = Color.Green;

		var obj = typeLibrary.GetSerializedObject( source );

		foreach ( var property in obj )
		{
			Console.WriteLine( $"{property.Name} = {property.GetValue<string>()}" );
		}

		var method = obj.Single( x => x.Name == "SetColorRed" );

		Assert.IsNull( method.RequiredParameterName );
		method.Invoke();

		Assert.AreEqual( source.Color, Color.Red );
	}
}
