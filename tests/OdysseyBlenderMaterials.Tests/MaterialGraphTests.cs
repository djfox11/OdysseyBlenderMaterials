using OdysseyBlenderMaterials.Export;
using OdysseyBlenderMaterials.Trace;
using Xunit;

namespace OdysseyBlenderMaterials.Tests;

public class MaterialGraphTests
{
    private static MaterialTrace Trace(params (string Name, Expr Value)[] outputs) => new()
    {
        ProgramIndex = 0,
        Outputs = outputs,
        VertexOutputs = [],
        Discards = [],
        Notes = [],
        Textures = [],
        OpaqueVaryings = new Dictionary<string, string>(),
        MaterialUniforms = [],
    };

    [Fact]
    public void CloudLayerColourIsItsLightBufferAndAlpha()
    {
        // alRenderCloudLayer writes oColor, not oLightBuf.
        var channels = MaterialGraph.Extract(Trace(
            ("oColor.x", new Leaf("r")), ("oColor.y", new Leaf("g")), ("oColor.z", new Leaf("b")), ("oColor.w", new Leaf("a"))));

        Assert.Equal("vec3(r, g, b)", ExprPrinter.Inline(channels.Values["lightBuf"]));
        Assert.Equal("a", ExprPrinter.Inline(channels.Values["lightAlpha"]));
    }

    [Fact]
    public void SceneBehindBecomesTransmission()
    {
        // Water: own light + tint · the frame buffer's colour behind it.
        var behind = Ex.Call("texture", [new Leaf("sampler:cFrameBufferTex"), new Leaf("screenUv")]);
        var light = Ex.Binary("+", new Leaf("own"), Ex.Binary("*", new Leaf("tint"), Ex.Swizzle(behind, "xyz")));
        var channels = MaterialGraph.Extract(Trace(("oLightBuf.xyz", light), ("oLightBuf.w", Ex.Num(1))));

        Assert.Equal("own", ExprPrinter.Inline(channels.Values["lightBuf"]));
        Assert.Equal("tint", ExprPrinter.Inline(channels.Values["transmission"]));
    }

    [Fact]
    public void LightBufferWinsOverColour()
    {
        var channels = MaterialGraph.Extract(Trace(
            ("oLightBuf.xyz", new Leaf("light")), ("oLightBuf.w", new Leaf("alpha")), ("oColor.xyz", new Leaf("colour")),
            ("oColor.w", new Leaf("colourAlpha"))));

        Assert.Equal("light", ExprPrinter.Inline(channels.Values["lightBuf"]));
        Assert.Equal("alpha", ExprPrinter.Inline(channels.Values["lightAlpha"]));
    }
}
