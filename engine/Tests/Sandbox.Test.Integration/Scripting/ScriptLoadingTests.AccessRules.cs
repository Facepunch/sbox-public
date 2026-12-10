namespace ScriptingTests;

public partial class ScriptLoadingTests
{
	private const string ScriptCollection = """
		class Bag : ICollection<byte>
		{
			private List<byte> items = new List<byte>();
			public Bag(byte value) { items.Add(value); }
			public int Count => items.Count;
			public bool IsReadOnly => true;
			public void Add(byte item) { }
			public void Clear() { }
			public bool Contains(byte item) => items.Contains(item);
			public bool Remove(byte item) => false;
			public void CopyTo(byte[] array, int index) { throw new InvalidOperationException("CopyTo was handed an array"); }
			public IEnumerator<byte> GetEnumerator() => items.GetEnumerator();
			System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => items.GetEnumerator();
		}
		""";

	/// <summary>
	/// LINQ fills arrays rented from the shared pool through ICollection.CopyTo. Scripts get the enumerating overloads compiled code is redirected to.
	/// </summary>
	[TestMethod]
	[DataRow( "return new Bag((byte)1).Concat(new Bag((byte)2)).ToArray();" )]
	[DataRow( "return new Bag((byte)1).Concat(new Bag((byte)2)).ToList().ToArray();" )]
	[DataRow( "var bags = new List<Bag>(); bags.Add(new Bag((byte)1)); bags.Add(new Bag((byte)2)); return bags.SelectMany(x => x).ToArray();" )]
	[DataRow( "var bags = new List<Bag>(); bags.Add(new Bag((byte)1)); bags.Add(new Bag((byte)2)); return bags.SelectMany(x => x).ToList().ToArray();" )]
	public void PooledCopiesNeverReachAScriptCollection( string body )
	{
		Assert.IsTrue( Game.Scripting.Load( ScriptCollection, "bag.csx" ), Game.Scripting.LastError?.ToString() );

		var script = Game.Scripting.CreateScript( body );
		var result = script.RunAndReturn<byte[]>();
		Assert.IsNull( script.LastError, script.LastError?.ToString() );
		CollectionAssert.AreEqual( new byte[] { 1, 2 }, result );
	}
}
