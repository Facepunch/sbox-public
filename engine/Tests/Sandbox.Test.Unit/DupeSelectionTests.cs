[TestClass]
public class DupeSelectionTests
{
	[TestMethod]
	public void ReselectingKeepsTheCurrentSpawnerWhileLoadingAndWhenReady()
	{
		var selection = new DupeSelection();
		var loading = new TaskCompletionSource<bool>();
		Assert.IsTrue( selection.Select( "first", null ) );
		Assert.IsFalse( selection.Select( "first", loading.Task ) );
		loading.SetResult( true );
		Assert.IsFalse( selection.Select( "first", loading.Task ) );
		Assert.IsTrue( selection.Select( "second", loading.Task ) );
		Assert.AreEqual( "second", selection.Json );
		Assert.IsTrue( selection.Select( null, loading.Task ) );
		Assert.IsNull( selection.Json );
	}

	[TestMethod]
	public void FailedLoadCanBeRetried()
	{
		var selection = new DupeSelection();
		selection.Select( "save", null );
		Assert.IsTrue( selection.Select( "save", Task.FromResult( false ) ) );
	}

	[TestMethod]
	public void ReselectingSupersedesPendingCopiesEvenWhenAnotherCopyFollows()
	{
		var selection = new DupeSelection();
		var ready = Task.FromResult( true );
		selection.Select( "save", null );
		var first = selection.RequestCopy();
		Assert.IsFalse( selection.Select( "save", ready ) );
		Assert.IsFalse( selection.Select( "old", ready, first ) );
		var second = selection.RequestCopy();
		Assert.IsFalse( selection.Select( "old", ready, first ) );
		Assert.AreEqual( "save", selection.Json );
		Assert.IsTrue( selection.Select( "new", ready, second ) );
		Assert.AreEqual( "new", selection.Json );
	}
}
