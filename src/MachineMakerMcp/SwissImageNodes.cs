namespace MachineMakerMcp;

// Optional image-bearing nodes of Type A (X2 - Y), separate from the head and the two rotary spindles.
internal static class SwissImageNodes
{
    private sealed record Slot(string Path, int Sample, string Sha256);

    private static readonly Dictionary<string, Slot> Slots = new(StringComparer.Ordinal)
    {
        ["Base"] = new("", 1, "dcc2600c3ccb300b905f368218667fef427057d9c6aebb7d8ab7861bd798fff8"),
        ["Y1"] = new("AxisY1", 2, "d1a42519d4baa76320a01df5981d553960d77d361edbbe4bc48587caf692df27"),
        ["Y2"] = new("AxisY2", 3, "8945aa069f2b821a8f3c1371bff89c35a7a7a13a937738cf517e67304bef6ff4"),
        ["X2"] = new("AxisX2", 4, "44f75f3828924bf86af4b5ad68677cf45063497899efcbfbfe7c86f62e2b0e55"),
        ["Z1"] = new("AxisZ1", 5, "6b09ab9289f361ac970093749a03f13aa90cc97b8210c6d206f1d0cbcda9f9ce"),
        ["Z2"] = new("AxisX2/AxisZ2", 6, "867d571ee97ac0feac75d6fdcfc738933f7affc07b7130e8ee004e0f236928da")
    };

    internal static void Validate(string[] roles)
    {
        if (roles is null || roles.Length > Slots.Count || roles.Any(r => r == null || !Slots.ContainsKey(r)) ||
            roles.Distinct(StringComparer.Ordinal).Count() != roles.Length)
            throw new InvalidDataException("SWISS_NODE_IMAGES_INVALID");
    }

    internal static string Stem(string role) => role == "Base" ? "Base" : "Axis" + role;
    internal static string XmlPath(string role) => Slots[role].Path;

    // The pinned ten-node probe uses different translations so that swapped images are detectable.
    internal static byte[] ControlImage(string role, byte[] fixture, CancellationToken token)
    {
        var slot = Slots[role];
        int i = slot.Sample;
        var image = OsdRigid.SetPose(fixture, [
            -1, 0, 0, 10 * i + 0.25,
            0, -1, 0, -20 * i - 0.5,
            0, 0, 1, 30 * i + 0.75,
            0, 0, 0, 1
        ], token);
        if (OsdTools.Hash(image) != slot.Sha256) throw new InvalidDataException("SWISS_DRAFT_PROFILE");
        return image;
    }
}
