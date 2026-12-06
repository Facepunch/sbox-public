namespace ScriptingTests;

public partial class ScriptFrameworkTests
{
	/// <summary>
	/// Dictionary iteration exposes the stored key and value.
	/// </summary>
	[TestMethod]
	public void ScriptsReadDictionaryEntries()
	{
		Check( """
			var scores = new Dictionary<string, int>();
			scores.Add("red", 7);
			foreach (var entry in scores)
			{
			    return entry.Key == "red" && entry.Value == 7;
			}
			return false;
			""" );
	}

	/// <summary>
	/// A native dictionary implementing both interfaces has one unambiguous lookup contract.
	/// </summary>
	[TestMethod]
	public void ScriptsReadNativeDictionaryImplementations()
	{
		var data = new System.Collections.ObjectModel.ReadOnlyDictionary<string, int>(
			new System.Collections.Generic.Dictionary<string, int> { ["score"] = 8 } );
		var script = Game.Scripting.CreateScript( """
			var found = data.TryGetValue("score", out var score);
			return found && score == 8 && data.ContainsKey("score") && data["score"] == 8 && data.Keys.Count == 1 && data.Values.Count == 1;
			""" );
		var result = script.With( "data", data ).RunAndReturn<bool>();
		Assert.IsNull( script.LastError, script.LastError?.ToString() );
		Assert.IsTrue( result );
	}

	/// <summary>
	/// Read-only and mutable dictionary declarations preserve lookup and mutation.
	/// </summary>
	[TestMethod]
	public void ScriptsUseDictionaryContracts()
	{
		Check( """
			var data = new Dictionary<string, int>();
			IDictionary<string, int> writable = data;
			IReadOnlyDictionary<string, int> readable = data;
			writable["points"] = 9;
			var found = readable.TryGetValue("points", out var points);
			return found && points == 9 && readable.ContainsKey("points") && readable["points"] == 9 && writable.Remove("points");
			""" );
	}

	/// <summary>
	/// Extension calls distinguish an existing value from each form of fallback.
	/// </summary>
	[TestMethod]
	public void ScriptsUseDictionaryFallbacks()
	{
		Check( """
			var scores = new Dictionary<string,int>();
			scores.Add("red", 8);
			return scores.GetValueOrDefault("red") == 8 && scores.GetValueOrDefault("blue") == 0 && scores.GetValueOrDefault("blue", 5) == 5;
			""" );
	}

	/// <summary>
	/// The lowest priority is removed first and an empty queue reports failure.
	/// </summary>
	[TestMethod]
	public void ScriptsDequeueByPriority()
	{
		Check( """
			var q = new System.Collections.Generic.PriorityQueue<string,int>();
			q.Enqueue("late", 9);
			q.Enqueue("first", 1);
			if (q.Peek() != "first" || !q.TryDequeue(out var value, out var priority))
			{
			    return false;
			}
			return value == "first" && priority == 1 && q.Dequeue() == "late" && q.Count == 0 && !q.TryDequeue(out var empty, out var ignored);
			""" );
	}

	/// <summary>
	/// Sets and dictionaries enumerate their contents in key order.
	/// </summary>
	[TestMethod]
	public void ScriptsEnumerateSortedCollections()
	{
		Check( """
			var d = new System.Collections.Generic.SortedDictionary<int,string>();
			d.Add(5, "late");
			d.Add(2, "first");
			var s = new System.Collections.Generic.SortedSet<int>();
			s.Add(4);
			s.Add(1);
			foreach (var pair in d)
			{
			    foreach (var n in s)
			    {
			        return n == 1 && pair.Key == 2 && d.Remove(5) && s.Remove(4);
			    }
			}
			return false;
			""" );
	}

	/// <summary>
	/// Resizing replaces the caller's array and preserves surviving elements.
	/// </summary>
	[TestMethod]
	public void ScriptsResizeArrays()
	{
		Check( """
			var values = System.Array.Empty<int>();
			System.Array.Resize<int>(ref values, 2);
			values[1] = 42;
			System.Array.Resize<int>(ref values, 3);
			return values.Length == 3 && values[1] == 42 && values[2] == 0;
			""" );
	}

	/// <summary>
	/// Peek preserves the item, removal returns it, and empty collections report false.
	/// </summary>
	[TestMethod]
	public void ScriptsTryQueueAndStackOperations()
	{
		Check( """
			var q = new Queue<int>();
			var s = new Stack<int>();
			q.Enqueue(7);
			s.Push(9);
			var peekQ = q.TryPeek(out var a);
			var peekS = s.TryPeek(out var b);
			var popQ = q.TryDequeue(out var c);
			var popS = s.TryPop(out var d);
			return peekQ && peekS && popQ && popS && a == 7 && b == 9 && c == 7 && d == 9 && !q.TryDequeue(out var e) && !s.TryPop(out var f);
			""" );
	}

	/// <summary>
	/// The default comparers work through the generic equality and ordering interfaces.
	/// </summary>
	[TestMethod]
	public void ScriptsUseDefaultComparers()
	{
		Check( """
			using System.Collections.Generic;
			IComparer<int> order = Comparer<int>.Default;
			IEqualityComparer<int> equality = EqualityComparer<int>.Default;
			return order.Compare(4, 3) > 0 && equality.Equals(4, 4) && !equality.Equals(3, 4) && equality.GetHashCode(4) == 4;
			""" );
	}

	/// <summary>
	/// Mutable and read-only views share membership and agree on set relationships.
	/// </summary>
	[TestMethod]
	public void ScriptsUseSetContracts()
	{
		Check( """
			using System.Collections.Generic;
			var items = new HashSet<int>();
			ISet<int> writable = items;
			IReadOnlySet<int> readable = items;
			writable.Add(4);
			var other = new int[] { 4, 8 };
			return readable.Contains(4) && readable.Overlaps(other) && writable.IsSubsetOf(other) && !readable.SetEquals(other);
			""" );
	}

	/// <summary>
	/// Creating an immutable range captures the elements independently of later array edits.
	/// </summary>
	[TestMethod]
	public void ScriptsBuildImmutableSnapshots()
	{
		Check( """
			using System.Collections.Immutable;
			var source = new int[] { 3, 4 };
			var snapshot = ImmutableArray.CreateRange<int>(source);
			source[0] = 9;
			return ImmutableArray<int>.Empty.IsDefaultOrEmpty && snapshot.Length == 2 && snapshot[0] == 3 && ImmutableArray.Create<int>(7)[0] == 7;
			""" );
	}

	/// <summary>
	/// A script-defined value implements typed equality and ordering.
	/// </summary>
	[TestMethod]
	public void ScriptsImplementValueComparisons()
	{
		Check( """
			public class Score : System.IEquatable<int>, System.IComparable<int>
			{
			    public int Points;
			    public bool Equals(int value) { return Points == value; }
			    public int CompareTo(int value) { return Points.CompareTo(value); }
			}
			var score = new Score { Points = 4 };
			System.IEquatable<int> equality = score;
			System.IComparable<int> order = score;
			return equality.Equals(4) && !equality.Equals(1) && order.CompareTo(1) > 0;
			""" );
	}

	/// <summary>
	/// Conditional updates and removals return the observed values.
	/// </summary>
	[TestMethod]
	public void ScriptsUpdateConcurrentDictionaries()
	{
		Check( """
			var d = new System.Collections.Concurrent.ConcurrentDictionary<string,int>();
			d["mp"] = 3;
			var mana = d["mp"];
			var added = d.TryAdd("hp", 7);
			var duplicate = d.TryAdd("hp", 8);
			var updated = d.TryUpdate("hp", 9, 7);
			var stale = d.TryUpdate("hp", 0, 7);
			var found = d.TryGetValue("hp", out var value);
			var removed = d.TryRemove("hp", out var last);
			return added && !duplicate && updated && !stale && found && value == 9 && removed && last == 9 && mana == 3 && d.Count == 1;
			""" );
	}

	/// <summary>
	/// Existing keys retain their values and updates receive the previous value.
	/// </summary>
	[TestMethod]
	public void ScriptsPopulateAndUpdateConcurrentCaches()
	{
		Check( """
			var cache = new System.Collections.Concurrent.ConcurrentDictionary<string,int>();
			System.Func<string,int> create = key => key.Length;
			System.Func<string,int,int> update = (key, previous) => previous + 1;
			var first = cache.GetOrAdd("cat", create);
			var existing = cache.GetOrAdd("cat", 99);
			var added = cache.AddOrUpdate("dog", 10, update);
			var changed = cache.AddOrUpdate("dog", create, update);
			return first == 3 && existing == 3 && added == 10 && changed == 11;
			""" );
	}
}
