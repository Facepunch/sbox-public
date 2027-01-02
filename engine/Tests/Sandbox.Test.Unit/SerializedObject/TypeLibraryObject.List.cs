
using System;
using System.Collections.Generic;

namespace SerializedObjectTests;


public partial class SerializedObjectTest
{
	[TestMethod]
	public void List_Type()
	{
		var source = new List<string>() { "one", "two", "three" };

		var obj = typeLibrary.GetSerializedObject( source ) as SerializedCollection;
		Assert.IsNotNull( obj );

		// iterate/list
		foreach ( var property in obj )
		{
			Assert.IsNotNull( property );
			Console.WriteLine( $"{property.Name} = {property.GetValue<string>()} ({property.PropertyType})" );
		}

		Assert.AreEqual( 3, obj.Count() );
		Assert.IsNotNull( obj.FirstOrDefault( x => x.Name == "0" ) );

		// adding one via collection
		obj.Add( "four" );
		Assert.AreEqual( 4, obj.Count() );

		// iterate/list
		foreach ( var property in obj )
		{
			Assert.IsNotNull( property );
			Console.WriteLine( $"{property.Name} = {property.GetValue<string>()} ({property.PropertyType})" );
		}

		// removing specific
		obj.RemoveAt( 2 );
		Assert.AreEqual( 3, obj.Count() );

		// Adding one manually
		source.Add( "five" );
		Assert.AreEqual( 4, obj.Count() );
	}

	[TestMethod]
	public void List_Value()
	{
		var source = new List<Vector3>() { Vector3.Up, Vector3.Down };

		var obj = typeLibrary.GetSerializedObject( source ) as SerializedCollection;
		Assert.IsNotNull( obj );

		// iterate/list
		foreach ( var property in obj )
		{
			Assert.IsNotNull( property );
			Console.WriteLine( $"{property.Name} = {property.GetValue<Vector3>()} ({property.PropertyType})" );
		}

		Assert.AreEqual( 2, obj.Count() );
		Assert.IsNotNull( obj.FirstOrDefault( x => x.Name == "0" ) );

		Assert.IsTrue( obj.First().TryGetAsObject( out var vectorObject ) );

		vectorObject.GetProperty( "x" ).SetValue( 32.0f );
		vectorObject.GetProperty( "y" ).SetValue( 33.0f );
		vectorObject.GetProperty( "z" ).SetValue( 34.0f );

		foreach ( var property in obj )
		{
			Assert.IsNotNull( property );
			Console.WriteLine( $"{property.Name} = {property.GetValue<Vector3>()} ({property.PropertyType})" );
		}

		// the writes through the sub-object should have changed the underlying list element
		Assert.AreEqual( new Vector3( 32, 33, 34 ), source[0] );
		Assert.AreEqual( new Vector3( 32, 33, 34 ), obj.First().GetValue<Vector3>() );
		Assert.AreEqual( Vector3.Down, source[1] );
	}

	public struct RangedFloatEntry
	{
		public RangedFloat Threshold { get; set; }
	}

	class RangedFloatEntryHolder
	{
		public List<RangedFloatEntry> Entries { get; set; } = new() { new RangedFloatEntry { Threshold = new RangedFloat( 2, 8 ) } };
	}

	SerializedObject GetThresholdObject( RangedFloatEntryHolder source )
	{
		var obj = typeLibrary.GetSerializedObject( source );

		Assert.IsTrue( obj.GetProperty( nameof( RangedFloatEntryHolder.Entries ) ).TryGetAsObject( out var entries ) );
		Assert.IsTrue( entries.First().TryGetAsObject( out var entry ) );
		Assert.IsTrue( entry.GetProperty( nameof( RangedFloatEntry.Threshold ) ).TryGetAsObject( out var threshold ) );

		return threshold;
	}

	/// <summary>
	/// The RangedFloat editor reads Range back when it changes. In a list of structs that read
	/// used to lose the change before it reached the list.
	/// Reproduces <see href="https://github.com/Facepunch/sbox-public/issues/2267">Facepunch/sbox-public#2267</see>.
	/// </summary>
	[TestMethod]
	public void ListStructRangedFloatKeepsRangeWhenListenerReads()
	{
		var source = new RangedFloatEntryHolder();
		var threshold = GetThresholdObject( source );
		var range = threshold.GetProperty( nameof( RangedFloat.Range ) );

		var seen = RangedFloat.RangeType.Between;
		threshold.OnPropertyChanged += _ => seen = range.GetValue<RangedFloat.RangeType>();

		range.SetValue( RangedFloat.RangeType.Fixed );
		Assert.AreEqual( RangedFloat.RangeType.Fixed, seen );
		Assert.AreEqual( RangedFloat.RangeType.Fixed, source.Entries[0].Threshold.Range );

		range.SetValue( RangedFloat.RangeType.Between );
		Assert.AreEqual( RangedFloat.RangeType.Between, seen );
		Assert.AreEqual( RangedFloat.RangeType.Between, source.Entries[0].Threshold.Range );
		Assert.AreEqual( 2.0f, source.Entries[0].Threshold.Min );
		Assert.AreEqual( 8.0f, source.Entries[0].Threshold.Max );
	}

	/// <summary>
	/// A property's own OnChanged runs before the struct is set on its parent, reading there mustn't lose the change either.
	/// </summary>
	[TestMethod]
	public void ListStructRangedFloatKeepsRangeWhenPropertyListenerReads()
	{
		var source = new RangedFloatEntryHolder();
		var range = GetThresholdObject( source ).GetProperty( nameof( RangedFloat.Range ) );

		var seen = RangedFloat.RangeType.Between;
		range.OnChanged += p => seen = p.GetValue<RangedFloat.RangeType>();

		range.SetValue( RangedFloat.RangeType.Fixed );
		Assert.AreEqual( RangedFloat.RangeType.Fixed, seen );
		Assert.AreEqual( RangedFloat.RangeType.Fixed, source.Entries[0].Threshold.Range );
	}

	/// <summary>
	/// If a listener throws part way through a change, later reads should still come from the real list.
	/// </summary>
	[TestMethod]
	public void ListStructRangedFloatReadsListAfterListenerThrows()
	{
		var source = new RangedFloatEntryHolder();
		var threshold = GetThresholdObject( source );

		threshold.OnPropertyChanged += _ => throw new Exception( "listener" );
		threshold.GetProperty( nameof( RangedFloat.Range ) ).SetValue( RangedFloat.RangeType.Fixed );

		source.Entries[0] = new RangedFloatEntry { Threshold = new RangedFloat( 5, 9 ) };

		Assert.AreEqual( 5.0f, threshold.GetProperty( nameof( RangedFloat.Min ) ).GetValue<float>() );
		Assert.AreEqual( 9.0f, threshold.GetProperty( nameof( RangedFloat.Max ) ).GetValue<float>() );
	}

	public struct RangedFloatFieldEntry
	{
		public RangedFloat Threshold;
	}

	/// <summary>
	/// A RangedFloat stored in a field should behave like one stored in a property: reading it back
	/// from a listener keeps the change, and each object above hears about the edited property once.
	/// </summary>
	[TestMethod]
	public void ListStructRangedFloatFieldKeepsRangeWhenListenerReads()
	{
		var source = new List<RangedFloatFieldEntry> { new() { Threshold = new RangedFloat( 2, 8 ) } };
		var entries = typeLibrary.GetSerializedObject( source );

		Assert.IsTrue( entries.First().TryGetAsObject( out var entry ) );

		var field = entry.GetProperty( nameof( RangedFloatFieldEntry.Threshold ) );
		Assert.IsTrue( field.IsField );
		Assert.IsTrue( field.TryGetAsObject( out var threshold ) );

		var range = threshold.GetProperty( nameof( RangedFloat.Range ) );

		var seen = RangedFloat.RangeType.Between;
		var thresholdChanges = 0;
		threshold.OnPropertyChanged += _ =>
		{
			seen = range.GetValue<RangedFloat.RangeType>();
			thresholdChanges++;
		};

		// Only count the edited property, the objects above can also hear about their own property being set
		var entryRangeChanges = 0;
		var listRangeChanges = 0;
		entry.OnPropertyChanged += p => entryRangeChanges += p == range ? 1 : 0;
		entries.OnPropertyChanged += p => listRangeChanges += p == range ? 1 : 0;

		range.SetValue( RangedFloat.RangeType.Fixed );
		Assert.AreEqual( RangedFloat.RangeType.Fixed, seen );
		Assert.AreEqual( RangedFloat.RangeType.Fixed, source[0].Threshold.Range );
		Assert.AreEqual( 1, thresholdChanges );
		Assert.AreEqual( 1, entryRangeChanges );
		Assert.AreEqual( 1, listRangeChanges );

		range.SetValue( RangedFloat.RangeType.Between );
		Assert.AreEqual( RangedFloat.RangeType.Between, seen );
		Assert.AreEqual( RangedFloat.RangeType.Between, source[0].Threshold.Range );
		Assert.AreEqual( 2.0f, source[0].Threshold.Min );
		Assert.AreEqual( 8.0f, source[0].Threshold.Max );
		Assert.AreEqual( 2, thresholdChanges );
		Assert.AreEqual( 2, entryRangeChanges );
		Assert.AreEqual( 2, listRangeChanges );
	}

	/// <summary>
	/// Listeners between the edited property and the list should always read the new value, and hear about
	/// the edited property once, whether or not the field also reports itself as changed.
	/// </summary>
	[TestMethod]
	public void ListStructRangedFloatFieldKeepsRangeWhenOuterListenersRead()
	{
		var source = new List<RangedFloatFieldEntry> { new() { Threshold = new RangedFloat( 2, 8 ) } };

		Assert.IsTrue( typeLibrary.GetSerializedObject( source ).First().TryGetAsObject( out var entry ) );

		var field = entry.GetProperty( nameof( RangedFloatFieldEntry.Threshold ) );
		Assert.IsTrue( field.IsField );
		Assert.IsTrue( field.TryGetAsObject( out var threshold ) );

		var range = threshold.GetProperty( nameof( RangedFloat.Range ) );

		var seenByField = new List<RangedFloat.RangeType>();
		var seenByEntry = new List<RangedFloat.RangeType>();
		var fieldRangeChanges = 0;

		field.OnChanged += p =>
		{
			seenByField.Add( field.GetValue<RangedFloat>().Range );
			fieldRangeChanges += p == range ? 1 : 0;
		};
		entry.OnPropertyChanged += _ => seenByEntry.Add( range.GetValue<RangedFloat.RangeType>() );

		range.SetValue( RangedFloat.RangeType.Fixed );

		Assert.AreEqual( RangedFloat.RangeType.Fixed, source[0].Threshold.Range );
		Assert.AreEqual( 1, fieldRangeChanges );
		Assert.AreNotEqual( 0, seenByEntry.Count );
		Assert.IsTrue( seenByField.All( x => x == RangedFloat.RangeType.Fixed ) );
		Assert.IsTrue( seenByEntry.All( x => x == RangedFloat.RangeType.Fixed ) );
	}

	/// <summary>
	/// The edited property's own OnChanged runs before the field is set on the entry, reading there mustn't lose the change either.
	/// </summary>
	[TestMethod]
	public void ListStructRangedFloatFieldKeepsRangeWhenPropertyListenerReads()
	{
		var source = new List<RangedFloatFieldEntry> { new() { Threshold = new RangedFloat( 2, 8 ) } };

		Assert.IsTrue( typeLibrary.GetSerializedObject( source ).First().TryGetAsObject( out var entry ) );
		Assert.IsTrue( entry.GetProperty( nameof( RangedFloatFieldEntry.Threshold ) ).TryGetAsObject( out var threshold ) );

		var range = threshold.GetProperty( nameof( RangedFloat.Range ) );

		var seen = RangedFloat.RangeType.Between;
		range.OnChanged += p => seen = p.GetValue<RangedFloat.RangeType>();

		range.SetValue( RangedFloat.RangeType.Fixed );
		Assert.AreEqual( RangedFloat.RangeType.Fixed, seen );
		Assert.AreEqual( RangedFloat.RangeType.Fixed, source[0].Threshold.Range );
	}

	public struct ArrayEntry
	{
		public int[] Values;
	}

	[TestMethod]
	public void ListStructArraySavesAndNotifiesOnce()
	{
		var source = new List<ArrayEntry> { new() { Values = new[] { 1, 2 } } };

		Assert.IsTrue( typeLibrary.GetSerializedObject( source ).First().TryGetAsObject( out var entry ) );
		var property = entry.GetProperty( nameof( ArrayEntry.Values ) );
		Assert.IsTrue( property.TryGetAsObject( out var obj ) );
		var array = (SerializedCollection)obj;
		Assert.AreEqual( 2, array.Count() );

		var changes = 0;
		property.OnChanged += _ => changes++;
		array.OnEntryAdded = array.OnEntryRemoved = () => property.GetValue<int[]>();

		array.Add( 3 );
		CollectionAssert.AreEqual( new[] { 1, 2, 3 }, source[0].Values );
		Assert.AreEqual( 1, changes );

		array.RemoveAt( 0 );
		CollectionAssert.AreEqual( new[] { 2, 3 }, source[0].Values );
		Assert.AreEqual( 2, changes );
	}

	public struct FloatFieldEntry
	{
		public float A;
		public float B;
	}

	/// <summary>
	/// A plain field's own OnChanged also runs before the struct is set on its parent, so reading the struct
	/// there mustn't lose the change.
	/// </summary>
	[TestMethod]
	public void ListStructFieldKeepsValueWhenPropertyListenerReads()
	{
		var source = new List<FloatFieldEntry> { new() { A = 1, B = 2 } };

		Assert.IsTrue( typeLibrary.GetSerializedObject( source ).First().TryGetAsObject( out var entry ) );

		var a = entry.GetProperty( nameof( FloatFieldEntry.A ) );
		var b = entry.GetProperty( nameof( FloatFieldEntry.B ) );
		Assert.IsTrue( a.IsField );

		var seenA = 0.0f;
		var seenB = 0.0f;
		a.OnChanged += _ =>
		{
			seenB = b.GetValue<float>();
			seenA = a.GetValue<float>();
		};

		a.SetValue( 5.0f );
		Assert.AreEqual( 5.0f, source[0].A );
		Assert.AreEqual( 2.0f, source[0].B );
		Assert.AreEqual( 5.0f, seenA );
		Assert.AreEqual( 2.0f, seenB );
	}
}
