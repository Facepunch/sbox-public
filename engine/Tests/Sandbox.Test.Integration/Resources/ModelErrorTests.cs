namespace ResourceTests;

/// <summary>
/// Loading no model gives the error model, which reports itself as an error.
/// </summary>
[TestClass]
public class ModelErrorTests
{
	[TestMethod]
	public void EmptyPathLoadsAnError()
	{
		var model = Model.Load( "" );

		Assert.AreSame( Model.Error, model );
		Assert.IsTrue( model.IsError );
	}
}
