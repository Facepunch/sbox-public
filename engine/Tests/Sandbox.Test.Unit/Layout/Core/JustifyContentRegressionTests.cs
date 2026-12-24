using Sandbox.Layout;

namespace LayoutTests.Core;

[TestClass]
public class JustifyContentRegressionTests
{
	// The imported start/end fixtures use the default justification. Pin the distinction explicitly.
	[TestMethod]
	[DataRow( false, false, 80f, 60f, 40f )]
	[DataRow( true, false, 40f, 20f, 0f )]
	[DataRow( false, true, 0f, 20f, 40f )]
	[DataRow( true, true, 40f, 60f, 80f )]
	public void RowReverseDistinguishesStartAndEnd( bool end, bool rightToLeft, float first, float second, float third )
	{
		var root = new LayoutNode();
		root.Style.Width = StyleLength.Points( 100 );
		root.Style.Height = StyleLength.Points( 100 );
		root.Style.FlexDirection = FlexDirection.RowReverse;
		root.Style.JustifyContent = end ? Justify.FlexEnd : Justify.FlexStart;

		for ( int i = 0; i < 3; i++ )
		{
			var child = new LayoutNode();
			child.Style.Width = StyleLength.Points( 20 );
			child.Style.Height = StyleLength.Points( 20 );
			root.AddChild( child );
		}

		root.CalculateLayout( float.NaN, float.NaN, rightToLeft ? Direction.RTL : Direction.LTR );
		var positions = root.Children.Select( child => FixtureGeometry.GetRect( child, false ).Left ).ToArray();
		CollectionAssert.AreEqual( new[] { first, second, third }, positions );
	}
}
