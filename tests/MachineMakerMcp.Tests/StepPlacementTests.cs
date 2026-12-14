using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class StepPlacementTests : IDisposable
{
    private const string Source = """
        ISO-10303-21;
        HEADER;
        FILE_DESCRIPTION(('Synthetic placements'),'2;1');
        FILE_NAME('fixture.step','2026-01-01T00:00:00',(''),(''),'','','');
        FILE_SCHEMA(('AUTOMOTIVE_DESIGN'));
        ENDSEC;
        DATA;
        /* #99=CONTEXT_DEPENDENT_SHAPE_REPRESENTATION(#41,#42); */
        #43=CONTEXT_DEPENDENT_SHAPE_REPRESENTATION(#41,#42);
        #42=PRODUCT_DEFINITION_SHAPE('','',#20);
        #41=(REPRESENTATION_RELATIONSHIP('','',#31,#30)
             REPRESENTATION_RELATIONSHIP_WITH_TRANSFORMATION(#40) SHAPE_REPRESENTATION_RELATIONSHIP());
        #40=ITEM_DEFINED_TRANSFORMATION('','',#60,#61);
        #20=NEXT_ASSEMBLY_USAGE_OCCURRENCE('fixture''s ; #99=PRODUCT();','', '',#10,#11,$);
        #34=SHAPE_DEFINITION_REPRESENTATION(#33,#31);
        #35=SHAPE_DEFINITION_REPRESENTATION(#32,#30);
        #32=PRODUCT_DEFINITION_SHAPE('','',#10);
        #33=PRODUCT_DEFINITION_SHAPE('','',#11);
        #30=SHAPE_REPRESENTATION('',(#61),#54);
        #31=SHAPE_REPRESENTATION('',(#60),#54);
        #10=PRODUCT_DEFINITION('design','',#5,#3);
        #11=PRODUCT_DEFINITION('design','',#6,#3);
        #5=PRODUCT_DEFINITION_FORMATION('','',#7);
        #6=PRODUCT_DEFINITION_FORMATION('','',#8);
        #7=PRODUCT('Assembly','Assembly','',(#4));
        #8=PRODUCT('Part','Part','',(#4));
        #3=PRODUCT_DEFINITION_CONTEXT('part definition',#1,'design');
        #4=PRODUCT_CONTEXT('',#1,'mechanical');
        #1=APPLICATION_CONTEXT('automotive design');
        #2=APPLICATION_PROTOCOL_DEFINITION('international standard','automotive_design',2000,#1);
        #54=(GEOMETRIC_REPRESENTATION_CONTEXT(3) GLOBAL_UNCERTAINTY_ASSIGNED_CONTEXT((#53))
             GLOBAL_UNIT_ASSIGNED_CONTEXT((#51,#52,#50)) REPRESENTATION_CONTEXT('','3D'));
        #53=UNCERTAINTY_MEASURE_WITH_UNIT(LENGTH_MEASURE(1.E-6),#50,'distance_accuracy_value','');
        #50=(LENGTH_UNIT() NAMED_UNIT(*) SI_UNIT(.MILLI.,.METRE.));
        #51=(NAMED_UNIT(*) PLANE_ANGLE_UNIT() SI_UNIT($,.RADIAN.));
        #52=(NAMED_UNIT(*) SI_UNIT($,.STERADIAN.) SOLID_ANGLE_UNIT());
        #60=AXIS2_PLACEMENT_3D('',#62,#64,#65);
        #61=AXIS2_PLACEMENT_3D('',#63,#66,#67);
        #62=CARTESIAN_POINT('',(1.,2.,3.));
        #63=CARTESIAN_POINT('',(1.E1,20.,30.));
        #64=DIRECTION('',(0.,0.,2.));
        #65=DIRECTION('',(0.,3.,0.));
        #66=DIRECTION('',(0.,-4.,0.));
        #67=DIRECTION('',(5.,0.,0.));
        ENDSEC;
        END-ISO-10303-21;
        """;

    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("mm-step-placements-");

    [Theory]
    [InlineData(".MILLI.", 1)]
    [InlineData(".CENTI.", 10)]
    [InlineData("$", 1000)]
    public async Task MapsChildMillimetresIntoRootUsingBothPlacementFrames(string prefix, int scale)
    {
        if (!OperatingSystem.IsWindows()) return;

        var (path, digest) = await WriteSource(Source.Replace(".MILLI.", prefix, StringComparison.Ordinal));
        using var document = JsonDocument.Parse(await StepTools.InspectStepPlacements(path, digest));
        var root = document.RootElement;
        Assert.Equal("mm.step-placements/1", root.GetProperty("schema").GetString());
        Assert.Equal(digest, root.GetProperty("sourceSha256").GetString());
        Assert.Equal("mm", root.GetProperty("units").GetString());
        Assert.Equal((double)scale, root.GetProperty("sourceToMm").GetDouble());
        Assert.False(root.GetProperty("converterRun").GetBoolean());
        Assert.False(root.GetProperty("geometryChecked").GetBoolean());

        var occurrence = Assert.Single(root.GetProperty("placements").EnumerateArray());
        Assert.Equal(20, Assert.Single(occurrence.GetProperty("path").EnumerateArray()).GetInt32());
        Assert.Equal(11, occurrence.GetProperty("definitionId").GetInt32());
        Assert.True(occurrence.GetProperty("leaf").GetBoolean());

        double[] expected =
        [
             0, 1,  0,  8 * scale,
             0, 0, -1, 23 * scale,
            -1, 0,  0, 31 * scale,
             0, 0,  0,  1
        ];
        var matrix = occurrence.GetProperty("matrix").EnumerateArray().Select(value => value.GetDouble()).ToArray();
        Assert.Equal(expected.Length, matrix.Length);
        for (var index = 0; index < expected.Length; index++)
            Assert.Equal(expected[index], matrix[index], precision: 9);
    }

    [Theory]
    [InlineData("#43=CONTEXT_DEPENDENT_SHAPE_REPRESENTATION(#41,#42);", "", "STEP_PLACEMENT_LINK")]
    [InlineData("#43=CONTEXT_DEPENDENT_SHAPE_REPRESENTATION(#41,#42);",
        "#43=CONTEXT_DEPENDENT_SHAPE_REPRESENTATION(#41,#42); #44=CONTEXT_DEPENDENT_SHAPE_REPRESENTATION(#41,#42);",
        "STEP_PLACEMENT_LINK")]
    [InlineData("REPRESENTATION_RELATIONSHIP('','',#31,#30)", "REPRESENTATION_RELATIONSHIP('','',#30,#31)",
        "STEP_PLACEMENT_LINK")]
    [InlineData("SI_UNIT(.MILLI.,.METRE.)", "SI_UNIT(.KILO.,.METRE.)", "STEP_PLACEMENT_UNITS")]
    [InlineData("GLOBAL_UNIT_ASSIGNED_CONTEXT((#51,#52,#50))", "GLOBAL_UNIT_ASSIGNED_CONTEXT((#51,#50))",
        "STEP_PLACEMENT_UNITS")]
    [InlineData("(0.,3.,0.)", "(0.,0.,0.)", "STEP_PLACEMENT_AXIS")]
    [InlineData("(0.,3.,0.)", "(0.,3.,1.)", "STEP_PLACEMENT_AXIS")]
    [InlineData("(1.E1,20.,30.)", "(1.E999,20.,30.)", "STEP_PLACEMENT_AXIS")]
    [InlineData("(1.E1,20.,30.)", "(1.E-999,20.,30.)", "STEP_PLACEMENT_AXIS")]
    [InlineData("#33,#31", "#33,#30", "STEP_PLACEMENT_LINK")]
    [InlineData("#60),#54", "#61),#54", "STEP_PLACEMENT_LINK")]
    [InlineData("#51,#52,#50", "#50,#52,#50", "STEP_PLACEMENT_UNITS")]
    [InlineData("#63,#66,#67", "#63,#66,#63", "STEP_PLACEMENT_LINK")]
    [InlineData("#67=DIRECTION('',(5.,0.,0.));", "#67=DIRECTION('unterminated);", "STEP_STRUCTURE_FORMAT")]
    public async Task RejectsInvalidPlacementSource(string original, string replacement, string code)
    {
        if (!OperatingSystem.IsWindows()) return;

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

    private async Task<(string Path, string Digest)> WriteSource(string source)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var path = Path.Combine(folder.FullName, "fixture.step");
        await File.WriteAllBytesAsync(path, bytes);
        return (path, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    private static async Task Reject(string path, string digest, string code)
    {
        var error = await Assert.ThrowsAsync<McpException>(() => StepTools.InspectStepPlacements(path, digest));
        Assert.Equal(code, error.Message);
    }

    public void Dispose() => folder.Delete(recursive: true);
}
