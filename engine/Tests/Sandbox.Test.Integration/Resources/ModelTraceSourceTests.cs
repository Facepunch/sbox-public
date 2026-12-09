namespace ResourceTests;

/// <summary>
/// A drawn copy of a model, like a lightmapped renderer's, traces as the model it copies.
/// </summary>
[TestClass]
public class ModelTraceSourceTests
{
	static Model Triangle( Vector3 center )
	{
		Vector3[] vertices = [center + new Vector3( -10, -10, 0 ), center + new Vector3( 10, -10, 0 ), center + new Vector3( 0, 10, 0 )];
		int[] indices = [0, 1, 2];
		return Model.Builder.AddTraceMesh( vertices, indices ).Create();
	}

	[TestMethod]
	public void CopyTracesAsItsSource()
	{
		var source = Triangle( Vector3.Zero );
		var copy = Triangle( new Vector3( 1000, 0, 0 ) );
		static bool HitsOrigin( Model model ) => model.Trace.Ray( new Vector3( 0, 0, 10 ), new Vector3( 0, 0, -10 ) ).Run().Hit;

		Assert.IsFalse( HitsOrigin( copy ) );

		copy.TraceSource = source;

		Assert.IsTrue( HitsOrigin( copy ) );
	}
}
