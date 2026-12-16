using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class StepFacetTests : IDisposable
{
    private const string TriangleLoop = "#140=POLY_LOOP('',(#90,#92,#91));";
    private const string QuadLoop = "#140=POLY_LOOP('',(#90,#92,#94,#91));";
    private const string QuadPoint = "#94=CARTESIAN_POINT('',(2.,3.,3.));";

    private const string Source = """
        ISO-10303-21;
        HEADER;
        FILE_DESCRIPTION(('Synthetic tetrahedron assembly'),'2;1');
        FILE_NAME('fixture.step','2026-01-01T00:00:00',(''),(''),'','','');
        FILE_SCHEMA(('AUTOMOTIVE_DESIGN'));
        ENDSEC;
        DATA;
        #1=APPLICATION_CONTEXT('automotive design');
        #2=APPLICATION_PROTOCOL_DEFINITION('international standard','automotive_design',2000,#1);
        #3=PRODUCT_DEFINITION_CONTEXT('part definition',#1,'design');
        #4=PRODUCT_CONTEXT('',#1,'mechanical');
        #5=PRODUCT('Root','Root','',(#4));
        #6=PRODUCT('Group','Group','',(#4));
        #7=PRODUCT('Tetrahedron','Tetrahedron','',(#4));
        #8=PRODUCT_DEFINITION_FORMATION('','',#5);
        #9=PRODUCT_DEFINITION_FORMATION('','',#6);
        #10=PRODUCT_DEFINITION_FORMATION('','',#7);
        #11=PRODUCT_DEFINITION('design','',#8,#3);
        #12=PRODUCT_DEFINITION('design','',#9,#3);
        #13=PRODUCT_DEFINITION('design','',#10,#3);
        #14=PRODUCT_DEFINITION_SHAPE('','',#11);
        #15=PRODUCT_DEFINITION_SHAPE('','',#12);
        #16=PRODUCT_DEFINITION_SHAPE('','',#13);
        #17=SHAPE_DEFINITION_REPRESENTATION(#14,#30);
        #18=SHAPE_DEFINITION_REPRESENTATION(#15,#31);
        #19=SHAPE_DEFINITION_REPRESENTATION(#16,#32);
        #20=NEXT_ASSEMBLY_USAGE_OCCURRENCE('Group B','Group B','',#11,#12,$);
        #21=NEXT_ASSEMBLY_USAGE_OCCURRENCE('Group A','Group A','',#11,#12,$);
        #22=NEXT_ASSEMBLY_USAGE_OCCURRENCE('Part','Part','',#12,#13,$);
        #30=SHAPE_REPRESENTATION('',(#60,#61,#62),#54);
        #31=SHAPE_REPRESENTATION('',(#60,#63),#54);
        #32=FACETED_BREP_SHAPE_REPRESENTATION('',(#60,#100),#54);
        #40=PRODUCT_DEFINITION_SHAPE('','',#20);
        #41=PRODUCT_DEFINITION_SHAPE('','',#21);
        #42=PRODUCT_DEFINITION_SHAPE('','',#22);
        #43=ITEM_DEFINED_TRANSFORMATION('','',#60,#62);
        #44=ITEM_DEFINED_TRANSFORMATION('','',#60,#61);
        #45=ITEM_DEFINED_TRANSFORMATION('','',#60,#63);
        #46=(REPRESENTATION_RELATIONSHIP('','',#31,#30)
             REPRESENTATION_RELATIONSHIP_WITH_TRANSFORMATION(#43) SHAPE_REPRESENTATION_RELATIONSHIP());
        #47=(REPRESENTATION_RELATIONSHIP('','',#31,#30)
             REPRESENTATION_RELATIONSHIP_WITH_TRANSFORMATION(#44) SHAPE_REPRESENTATION_RELATIONSHIP());
        #48=(REPRESENTATION_RELATIONSHIP('','',#32,#31)
             REPRESENTATION_RELATIONSHIP_WITH_TRANSFORMATION(#45) SHAPE_REPRESENTATION_RELATIONSHIP());
        #49=CONTEXT_DEPENDENT_SHAPE_REPRESENTATION(#46,#40);
        #55=CONTEXT_DEPENDENT_SHAPE_REPRESENTATION(#47,#41);
        #56=CONTEXT_DEPENDENT_SHAPE_REPRESENTATION(#48,#42);
        #50=(LENGTH_UNIT() NAMED_UNIT(*) SI_UNIT(.MILLI.,.METRE.));
        #51=(NAMED_UNIT(*) PLANE_ANGLE_UNIT() SI_UNIT($,.RADIAN.));
        #52=(NAMED_UNIT(*) SI_UNIT($,.STERADIAN.) SOLID_ANGLE_UNIT());
        #53=UNCERTAINTY_MEASURE_WITH_UNIT(LENGTH_MEASURE(1.E-6),#50,'distance_accuracy_value','');
        #54=(GEOMETRIC_REPRESENTATION_CONTEXT(3) GLOBAL_UNCERTAINTY_ASSIGNED_CONTEXT((#53))
             GLOBAL_UNIT_ASSIGNED_CONTEXT((#50,#51,#52)) REPRESENTATION_CONTEXT('','3D'));
        #60=AXIS2_PLACEMENT_3D('',#64,#68,#69);
        #61=AXIS2_PLACEMENT_3D('',#65,#68,#69);
        #62=AXIS2_PLACEMENT_3D('',#66,#68,#70);
        #63=AXIS2_PLACEMENT_3D('',#67,#68,#69);
        #64=CARTESIAN_POINT('',(0.,0.,0.));
        #65=CARTESIAN_POINT('',(1.E1,20.,30.));
        #66=CARTESIAN_POINT('',(-12.,8.000000123,41.));
        #67=CARTESIAN_POINT('',(2.,3.,5.));
        #68=DIRECTION('',(0.,0.,1.));
        #69=DIRECTION('',(1.,0.,0.));
        #70=DIRECTION('',(0.,1.,0.));
        #71=DIRECTION('',(0.,0.,-1.));
        #72=DIRECTION('',(0.,-1.,0.));
        #73=DIRECTION('',(-1.,0.,0.));
        #74=DIRECTION('',(0.5773502691896258,0.5773502691896258,0.5773502691896258));
        #75=DIRECTION('',(-0.7071067811865475,0.7071067811865475,0.));
        #90=CARTESIAN_POINT('',(1.,2.,3.));
        #91=CARTESIAN_POINT('',(2.,2.,3.));
        #92=CARTESIAN_POINT('',(1.,3.,3.));
        #93=CARTESIAN_POINT('',(1.,2.,4.));
        #100=FACETED_BREP('Tetrahedron',#101);
        #101=CLOSED_SHELL('',(#113,#110,#112,#111));
        #110=FACE_SURFACE('',(#120),#130,.T.);
        #111=FACE_SURFACE('',(#121),#131,.T.);
        #112=FACE_SURFACE('',(#122),#132,.T.);
        #113=FACE_SURFACE('',(#123),#133,.T.);
        #120=FACE_OUTER_BOUND('',#140,.T.);
        #121=FACE_OUTER_BOUND('',#141,.T.);
        #122=FACE_OUTER_BOUND('',#142,.T.);
        #123=FACE_OUTER_BOUND('',#143,.T.);
        #130=PLANE('',#150);
        #131=PLANE('',#151);
        #132=PLANE('',#152);
        #133=PLANE('',#153);
        #140=POLY_LOOP('',(#90,#92,#91));
        #141=POLY_LOOP('',(#90,#91,#93));
        #142=POLY_LOOP('',(#90,#93,#92));
        #143=POLY_LOOP('',(#91,#92,#93));
        #150=AXIS2_PLACEMENT_3D('',#90,#71,#70);
        #151=AXIS2_PLACEMENT_3D('',#90,#72,#69);
        #152=AXIS2_PLACEMENT_3D('',#90,#73,#68);
        #153=AXIS2_PLACEMENT_3D('',#91,#74,#75);
        ENDSEC;
        END-ISO-10303-21;
        """;

    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("mm-step-facets-");

    [Theory]
    [InlineData(".MILLI.", 1)]
    [InlineData(".CENTI.", 10)]
    [InlineData("$", 1000)]
    public async Task MapsLeafTrianglesIntoRootInShellAndLoopOrder(string prefix, int scale)
    {
        if (!OperatingSystem.IsWindows()) return;

        var (path, digest) = await WriteSource(Source.Replace(".MILLI.", prefix, StringComparison.Ordinal));
        using var document = JsonDocument.Parse(await StepTools.InspectStepFacets(path, digest));
        var root = document.RootElement;
        Assert.Equal("mm.step-facets/1", root.GetProperty("schema").GetString());
        Assert.Equal(digest, root.GetProperty("sourceSha256").GetString());
        Assert.Equal("mm", root.GetProperty("units").GetString());
        Assert.Equal((double)scale, root.GetProperty("sourceToMm").GetDouble());
        Assert.Equal("assembly-root", root.GetProperty("frame").GetString());
        Assert.False(root.GetProperty("converterRun").GetBoolean());
        Assert.False(root.GetProperty("topologyChecked").GetBoolean());
        Assert.Equal(8, root.GetProperty("triangleCount").GetInt32());

        var parts = root.GetProperty("parts").EnumerateArray().ToArray();
        Assert.Equal(2, parts.Length);
        // The intermediate offset (2,3,5) also rotates with the top-level frame.
        AssertPart(parts[0], [20, 22], scale, [[-17, 11.000000123, 49], [-17, 12.000000123, 49],
            [-18, 11.000000123, 49], [-17, 11.000000123, 50]]);
        AssertPart(parts[1], [21, 22], scale, [[13, 25, 38], [14, 25, 38], [13, 26, 38], [13, 25, 39]]);
    }

    [Fact]
    public void RejectsCornerThatTurnsInwardAfterLargeTranslation()
    {
        const double shift = 4503599627370496; // At 2^52 the spacing between adjacent doubles is 1.
        double[][] points = [[0, 0, 0], [5, 0, 0], [2.49, 2.4, 0], [0, 4, 0]];
        double[] pose = [1, 0, 0, shift, 0, 1, 0, shift, 0, 0, 1, 0, 0, 0, 0, 1];
        var error = Assert.Throws<McpException>(() =>
            StepTriangle.Transform(points, [0, 0, 0], [0, 0, 1], [1, 0, 0], 1, pose));
        Assert.Equal("STEP_FACET_PLANE", error.Message);
        pose[3] = pose[7] = 0;
        Assert.Equal(4, StepTriangle.Transform(points, [0, 0, 0], [0, 0, 1], [1, 0, 0], 1, pose).Length);
    }

    [Fact]
    public async Task SplitsQuadInLoopOrderAlongsideTrianglesInEachOccurrence()
    {
        if (!OperatingSystem.IsWindows()) return;

        var (path, digest) = await WriteSource(WithQuad());
        using var document = JsonDocument.Parse(await StepTools.InspectStepFacets(path, digest));
        var root = document.RootElement;
        Assert.Equal(10, root.GetProperty("triangleCount").GetInt32());
        var parts = root.GetProperty("parts").EnumerateArray().ToArray();
        Assert.Equal(2, parts.Length);
        AssertPart(parts[0], [20, 22], 1, [[-17, 11.000000123, 49], [-17, 12.000000123, 49],
            [-18, 11.000000123, 49], [-17, 11.000000123, 50], [-18, 12.000000123, 49]], quad: true);
        AssertPart(parts[1], [21, 22], 1, [[13, 25, 38], [14, 25, 38], [13, 26, 38],
            [13, 25, 39], [14, 26, 38]], quad: true);
    }

    [Theory]
    [InlineData("(#90,#92,#94,#91)", "(#90,#92,#94,#91,#93)", "STEP_FACET_FORMAT")]
    [InlineData("(#90,#92,#94,#91)", "(#90,#92,#94,#92)", "STEP_FACET_LINK")]
    [InlineData("(#90,#92,#94,#91)", "(#90,#92,#94,#999)", "STEP_FACET_LINK")]
    [InlineData("(#90,#92,#94,#91)", "(#90,#92,#91,#94)", "STEP_FACET_PLANE")]
    [InlineData("(#90,#92,#94,#91)", "(#90,#91,#94,#92)", "STEP_FACET_PLANE")]
    [InlineData("(2.,3.,3.)", "(1.25,2.25,3.)", "STEP_FACET_PLANE")]
    [InlineData("(2.,3.,3.)", "(2.,3.,3.01)", "STEP_FACET_PLANE")]
    [InlineData(QuadPoint + "\n" + QuadLoop,
        "#94=CARTESIAN_POINT('',(2.,3.,3.01));\n#140=POLY_LOOP('',(#91,#90,#92,#94));", "STEP_FACET_PLANE")]
    [InlineData("(2.,3.,3.)", "(1.5,2.5,3.)", "STEP_FACET_DEGENERATE")]
    [InlineData("(2.,3.,3.)", "(2.,2.,3.)", "STEP_FACET_DEGENERATE")]
    public async Task RejectsInvalidQuad(string original, string replacement, string code)
    {
        if (!OperatingSystem.IsWindows()) return;

        var source = WithQuad();
        Assert.Contains(original, source, StringComparison.Ordinal);
        var (path, digest) = await WriteSource(source.Replace(original, replacement, StringComparison.Ordinal));
        await Reject(path, digest, code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnforcesExpandedTriangleLimitAcrossOccurrences(bool includeTriangle)
    {
        if (!OperatingSystem.IsWindows()) return;

        var faceIds = new List<string>();
        var records = new StringBuilder();
        for (int index = 0; index < 1024; index++)
        {
            int face = 1000 + 3 * index;
            int bound = face + 1;
            int loop = face + 2;
            faceIds.Add($"#{face}");
            records.AppendLine($"#{face}=FACE_SURFACE('',(#{bound}),#130,.T.);");
            records.AppendLine($"#{bound}=FACE_OUTER_BOUND('',#{loop},.T.);");
            records.AppendLine($"#{loop}=POLY_LOOP('',(#90,#92,#94,#91));");
        }
        if (includeTriangle) faceIds.Add("#113");

        var source = WithQuad()
            .Replace("(#113,#110,#112,#111)", $"({string.Join(',', faceIds)})", StringComparison.Ordinal)
            .Replace(QuadLoop, QuadLoop + "\n" + records, StringComparison.Ordinal);
        var (path, digest) = await WriteSource(source);
        if (includeTriangle)
        {
            await Reject(path, digest, "STEP_FACET_LIMIT");
            return;
        }

        using var document = JsonDocument.Parse(await StepTools.InspectStepFacets(path, digest));
        var root = document.RootElement;
        Assert.Equal(4096, root.GetProperty("triangleCount").GetInt32());
        var parts = root.GetProperty("parts").EnumerateArray().ToArray();
        Assert.Equal(2, parts.Length);
        Assert.All(parts, part => Assert.Equal(2048, part.GetProperty("triangles").GetArrayLength()));
    }

    [Theory]
    [InlineData("#100=FACETED_BREP('Tetrahedron',#101);", "#100=FACETED_BREP('Tetrahedron',#999);", "STEP_FACET_LINK")]
    [InlineData("(#113,#110,#112,#111)", "(#110,#110,#112,#111)", "STEP_FACET_LINK")]
    [InlineData("(#90,#92,#91)", "(#90,#92,#999)", "STEP_FACET_LINK")]
    [InlineData("(#90,#92,#91)", "(#90,#92,#68)", "STEP_FACET_LINK")]
    [InlineData("(#90,#92,#91)", "(#90,#92,#90)", "STEP_FACET_LINK")]
    [InlineData("(#90,#92,#91)", "(#90,#92)", "STEP_FACET_FORMAT")]
    [InlineData("FACE_OUTER_BOUND('',#140,.T.)", "FACE_OUTER_BOUND('',#140,.F.)", "STEP_FACET_FORMAT")]
    [InlineData("FACE_SURFACE('',(#120),#130,.T.)", "FACE_SURFACE('',(#120),#130,.F.)", "STEP_FACET_FORMAT")]
    [InlineData("#90=CARTESIAN_POINT('',(1.,2.,3.));", "#90=CARTESIAN_POINT('',(2.,2.,3.));", "STEP_FACET_DEGENERATE")]
    [InlineData("#90=CARTESIAN_POINT('',(1.,2.,3.));", "#90=CARTESIAN_POINT('',(1.5,2.5,3.));", "STEP_FACET_DEGENERATE")]
    [InlineData("AXIS2_PLACEMENT_3D('',#90,#71,#70)", "AXIS2_PLACEMENT_3D('',#93,#71,#70)", "STEP_FACET_PLANE")]
    [InlineData("(#90,#92,#91)", "(#90,#91,#92)", "STEP_FACET_PLANE")]
    [InlineData("(-12.,8.000000123,41.)", "(1.E22,1.E22,1.E22)", "STEP_FACET_DEGENERATE")]
    [InlineData("('',(#60,#100),#54)", "('',(#60,#100,#101),#54)", "STEP_FACET_LINK")]
    [InlineData("('',(#60,#63),#54)", "('',(#60,#63,#100),#54)", "STEP_FACET_LINK")]
    [InlineData("#130=PLANE('',#150);", "#130=PLANE('',#71);", "STEP_FACET_LINK")]
    [InlineData("('',(#120),#130,.T.)", "('',(#120,#121),#130,.T.)", "STEP_FACET_FORMAT")]
    public async Task RejectsInvalidFacetSource(string original, string replacement, string code)
    {
        if (!OperatingSystem.IsWindows()) return;

        Assert.Contains(original, Source, StringComparison.Ordinal);
        var (path, digest) = await WriteSource(Source.Replace(original, replacement, StringComparison.Ordinal));
        await Reject(path, digest, code);
    }

    [Fact]
    public async Task RejectsSourceWithMismatchedDigest()
    {
        if (!OperatingSystem.IsWindows()) return;

        var (path, _) = await WriteSource(Source);
        await Reject(path, new string('0', 64), "STEP_DIGEST_MISMATCH");
    }

    private static string WithQuad() => Source.Replace(TriangleLoop, QuadPoint + "\n" + QuadLoop,
        StringComparison.Ordinal);

    private static void AssertPart(JsonElement part, int[] path, int scale, double[][] expectedPoints, bool quad = false)
    {
        Assert.Equal(path, ReadIds(part.GetProperty("path")));
        Assert.Equal(13, part.GetProperty("definitionId").GetInt32());
        Assert.Equal(100, part.GetProperty("solidId").GetInt32());

        int[] faceIds = quad ? [113, 110, 110, 112, 111] : [113, 110, 112, 111];
        int[][] pointIds = quad
            ? [[91, 92, 93], [90, 92, 94], [90, 94, 91], [90, 93, 92], [90, 91, 93]]
            : [[91, 92, 93], [90, 92, 91], [90, 93, 92], [90, 91, 93]];
        var triangles = part.GetProperty("triangles").EnumerateArray().ToArray();
        Assert.Equal(faceIds.Length, triangles.Length);
        for (var index = 0; index < triangles.Length; index++)
        {
            var triangle = triangles[index];
            Assert.Equal(faceIds[index], triangle.GetProperty("faceId").GetInt32());
            Assert.Equal(pointIds[index], ReadIds(triangle.GetProperty("pointIds")));

            var points = triangle.GetProperty("points").EnumerateArray().ToArray();
            Assert.Equal(3, points.Length);
            for (var vertex = 0; vertex < points.Length; vertex++)
            {
                var expected = expectedPoints[pointIds[index][vertex] - 90];
                var actual = points[vertex].EnumerateArray().Select(value => value.GetDouble()).ToArray();
                Assert.Equal(3, actual.Length);
                for (var axis = 0; axis < actual.Length; axis++)
                    Assert.Equal(expected[axis] * scale, actual[axis], precision: 9);
            }
        }
    }

    private static int[] ReadIds(JsonElement list) => list.EnumerateArray().Select(value => value.GetInt32()).ToArray();

    [Fact]
    public async Task BuiltInExportRecordsPlacedOccurrencesInMillimeters()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (path, pin) = await WriteSource(Source);
        File.Move(path, Path.Combine(folder.FullName, "pair.step"));
        string output = Path.Combine(folder.FullName, "export");
        StepStandalone.Export(Encoding.UTF8.GetBytes(Source), output);
        var bytes = StepWorker.BuildManifest(folder.FullName, "builtin", pin, general: true);
        var manifest = AssemblyTools.CheckStepManifest(bytes, confirmed: true);
        Assert.Equal(2, manifest.Images.Count);
        Assert.Equal(5, manifest.Nodes);
        var first = File.ReadAllBytes(Path.Combine(output, manifest.Occurrences[0].Model));
        var mesh = OsdExchange.Read(first, default, out _);
        Assert.NotNull(mesh.min);
        Assert.NotNull(mesh.max);
        Assert.Equal(-18d, mesh.min[0], 5);
        Assert.Equal(50d, mesh.max[2], 5);
    }

    [Fact]
    public void ConvertsConcaveReversedBoundKeepingFaceColors()
    {
        var source = Source.Replace(TriangleLoop, """
            #94=CARTESIAN_POINT('',(2.,3.,3.));
            #95=CARTESIAN_POINT('',(1.5,2.4,3.));
            #140=POLY_LOOP('',(#91,#94,#95,#92,#90));
            """).Replace("#140,.T.", "#140,.F.");
        var geometry = StepPart21.ReadFacets(Encoding.UTF8.GetBytes(source), default, polygons: true);
        var part = geometry.Parts[0];
        var triangles = part.Triangles.Where(t => t.FaceId == 110).ToArray();
        Assert.Equal(3, triangles.Length);
        Assert.Equal(0.7, triangles.Sum(t =>
        {
            var a = t.Points[0]; var b = t.Points[1]; var c = t.Points[2];
            return Math.Abs((b[0]-a[0])*(c[1]-a[1]) - (c[0]-a[0])*(b[1]-a[1])) / 2;
        }), 8);
        var colors = part.Triangles.Select(t => t.FaceId == 110 ?
            System.Numerics.Vector3.UnitX : System.Numerics.Vector3.UnitY).ToArray();
        var osd = StepFacetImage.Encode(part, default, colors: colors);
        Assert.Equal(4, osd[239]);
        Assert.Equal(3 * part.Triangles.Length, OsdExchange.Read(osd, default, out _).surfaceVertices);
        var crossing = source.Replace("#91,#94,#95,#92,#90", "#91,#92,#94,#95,#90");
        Assert.Throws<McpException>(() => StepPart21.ReadFacets(Encoding.UTF8.GetBytes(crossing), default, polygons: true));
    }

    [Fact]
    public async Task ConvertsFacetedFaceWithInnerBound()
    {
        var source = Source.Replace("(#120),#130", "(#125,#120),#130").Replace(TriangleLoop, """
            #94=CARTESIAN_POINT('',(2.,3.,3.));
            #95=CARTESIAN_POINT('',(1.2,2.2,3.));
            #96=CARTESIAN_POINT('',(1.8,2.2,3.));
            #97=CARTESIAN_POINT('',(1.8,2.8,3.));
            #98=CARTESIAN_POINT('',(1.2,2.8,3.));
            #125=FACE_BOUND('',#145,.T.);
            #140=POLY_LOOP('',(#90,#92,#94,#91));
            #145=POLY_LOOP('',(#95,#96,#97,#98));
            """);
        var (path, digest) = await WriteSource(source);
        using var inspection = JsonDocument.Parse(await StepTools.InspectStepSource(path));
        Assert.Equal("convert_step_to_osd", inspection.RootElement.GetProperty("osdConversionTool").GetString());
        Assert.Equal(digest, inspection.RootElement.GetProperty("sourceSha256").GetString());
        var geometry = StepPart21.ReadFacets(Encoding.UTF8.GetBytes(source), default, polygons: true);
        var triangles = geometry.Parts[0].Triangles.Where(t => t.FaceId == 110).ToArray();
        Assert.Equal(8, triangles.Length);
        Assert.Equal(0.64, triangles.Sum(t =>
        {
            var a = t.Points[0]; var b = t.Points[1]; var c = t.Points[2];
            return Math.Abs((b[0]-a[0])*(c[1]-a[1]) - (c[0]-a[0])*(b[1]-a[1])) / 2;
        }), 8);
        foreach (var (a,b) in new[] { (95,96), (96,97), (97,98), (98,95) })
            Assert.Single(triangles, t => t.PointIds.Contains(a) && t.PointIds.Contains(b));
        var crossing = source.Replace("(1.8,2.8,3.)", "(2.1,2.8,3.)");
        Assert.Throws<McpException>(() => StepPart21.ReadFacets(Encoding.UTF8.GetBytes(crossing), default, polygons: true));
    }

    [Fact]
    public async Task ImportsScopedStepColorAndKeepsTransparencyAndMaterialInManifest()
    {
        if (!OperatingSystem.IsWindows() || !StepStandalone.BrepAvailable) return;
        int end = Source.LastIndexOf("ENDSEC;", StringComparison.Ordinal);
        var source = Source.Insert(end, """
            #200=STYLED_ITEM('',(#201),#100);
            #201=PRESENTATION_STYLE_ASSIGNMENT((#202));
            #202=SURFACE_STYLE_USAGE(.BOTH.,#203);
            #203=SURFACE_SIDE_STYLE('',(#204));
            #204=SURFACE_STYLE_RENDERING_WITH_PROPERTIES(.NORMAL_SHADING.,#205,(#206));
            #205=COLOUR_RGB('',0.,1.,0.);
            #206=SURFACE_STYLE_TRANSPARENT(0.75);
            #210=CONTEXT_DEPENDENT_OVER_RIDING_STYLED_ITEM('',(#211),#100,#200);
            #211=PRESENTATION_STYLE_BY_CONTEXT((#212),#49);
            #212=SURFACE_STYLE_USAGE(.BOTH.,#213);
            #213=SURFACE_SIDE_STYLE('',(#214));
            #214=SURFACE_STYLE_RENDERING_WITH_PROPERTIES(.NORMAL_SHADING.,#215,(#216));
            #215=COLOUR_RGB('',1.,0.,0.);
            #216=SURFACE_STYLE_TRANSPARENT(0.25);
            #220=PROPERTY_DEFINITION('material property','',#13);
            #221=PROPERTY_DEFINITION_REPRESENTATION(#220,#222);
            #222=REPRESENTATION('',(#223),#54);
            #223=DESCRIPTIVE_REPRESENTATION_ITEM('material name','Glass');
            """);
        var (path, pin) = await WriteSource(source);
        File.Move(path, Path.Combine(folder.FullName, "pair.step"));
        string output = Path.Combine(folder.FullName, "export");
        StepStandalone.Export(Encoding.UTF8.GetBytes(source), output, sourceDirectory: folder.FullName);
        using var manifest = JsonDocument.Parse(StepWorker.BuildManifest(folder.FullName, "builtin", pin, general: true));
        var models = manifest.RootElement.GetProperty("models").EnumerateArray().ToArray();
        Assert.Equal(2, models.Length);
        var results = new Dictionary<double, (float Red, float Green)>();
        foreach (var model in models)
        {
            var look = model.GetProperty("appearance");
            Assert.Equal(4, look.GetProperty("coloredTriangles").GetInt32());
            var material = Assert.Single(look.GetProperty("materials").EnumerateArray());
            Assert.Equal("Glass", material.GetProperty("name").GetString());
            var run = Assert.Single(look.GetProperty("transparency").EnumerateArray());
            Assert.Equal(0, run.GetProperty("firstTriangle").GetInt32());
            Assert.Equal(4, run.GetProperty("triangleCount").GetInt32());
            byte[] osd = File.ReadAllBytes(Path.Combine(output, model.GetProperty("path").GetString()!));
            Assert.Equal(4, osd[239]);
            results.Add(run.GetProperty("transparency").GetDouble(),
                (BitConverter.ToSingle(osd, 240), BitConverter.ToSingle(osd, 244)));
        }
        Assert.Equal((1f, 0f), results[0.25]);
        Assert.Equal((0f, 1f), results[0.75]);
    }

    private async Task<(string Path, string Digest)> WriteSource(string source)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var path = Path.Combine(folder.FullName, "fixture.step");
        await File.WriteAllBytesAsync(path, bytes);
        return (path, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    private static async Task Reject(string path, string digest, string code)
    {
        var error = await Assert.ThrowsAsync<McpException>(() => StepTools.InspectStepFacets(path, digest));
        Assert.Equal(code, error.Message);
    }

    public void Dispose() => folder.Delete(recursive: true);
}
