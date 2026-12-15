using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public sealed record ChPairBody(string NodeId, string OsdSha256, string ChSha256,
    double[] SeparatedToBase, double[] OverlapToBase);

public static partial class OsdTools
{
    [McpServerTool(Name = "check_ch_pair", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Проверить ожидаемые зазор и пересечение двух узлов по CH в двух статических позах. " +
        "Для контрольного Swiss Type A после аудита передайте controlChPairArguments без изменений. " +
        "При Y2=7 мм ожидается зазор, при Y2=10 мм — намеренное пересечение. " +
        "Для каждого узла передайте nodeId, osdSha256 и chSha256 из audit_machine_files и две матрицы " +
        "из системы родителя ImageFile в Base. Преобразование OSD уже в вершинах CHMaker. " +
        "Активность узлов и позы задаёт вызывающая сторона. Без CAM и проверки траектории.")]
    public static Task<string> CheckChPair(
        [Description("Локальная схема XML со ссылками на OSD и CH.")] string path,
        [Description("Зафиксированный SHA-256 XML в нижнем регистре.")] string sourceSha256,
        [Description("Первое тело. separatedToBase и overlapToBase — жёсткие матрицы 4 × 4 по строкам, мм.")]
        ChPairBody firstBody,
        [Description("Второе тело в тех же двух положениях станка и той же системе Base.")]
        ChPairBody secondBody,
        [Description("Допуск вдоль оси проекции, мм.")] double toleranceMm = 0.001,
        CancellationToken cancellationToken = default) => Run(cancellationToken, async () =>
    {
        static bool Valid(ChPairBody body) => body is not null &&
            !string.IsNullOrWhiteSpace(body.NodeId) && body.NodeId.Length <= 255 && body.NodeId.Trim() == body.NodeId &&
            body.SeparatedToBase != null && AssemblyTools.IsRigid(body.SeparatedToBase) &&
            body.OverlapToBase != null && AssemblyTools.IsRigid(body.OverlapToBase);

        if (!Valid(firstBody) || !Valid(secondBody) || firstBody.NodeId == secondBody.NodeId ||
            !double.IsFinite(toleranceMm) || toleranceMm <= 0)
            throw new McpException("CH_PAIR_INPUT");
        var xml = await Snapshot(path, sourceSha256, cancellationToken, ".xml", limit: LinksXmlLimit);
        var links = ParseLinks(xml, cancellationToken);
        LinkOccurrence Find(string id) => links.Where(link => link.ParentId == id).Take(2).ToArray() switch
        {
            [var link] => link,
            [] => throw new McpException("CH_PAIR_MISSING_LINK"),
            _ => throw new McpException("CH_PAIR_AMBIGUOUS_LINK")
        };
        var (first, second) = await LoadContactPair(path,
            Find(firstBody.NodeId), new(firstBody.OsdSha256, firstBody.ChSha256),
            Find(secondBody.NodeId), new(secondBody.OsdSha256, secondBody.ChSha256), cancellationToken, allowShared: true);
        var result = SwissTools.CompareContactFrames(first, second,
            new(firstBody.SeparatedToBase, secondBody.SeparatedToBase),
            new(firstBody.OverlapToBase, secondBody.OverlapToBase), toleranceMm, cancellationToken);
        return new
        {
            schema = "mm.ch-pair/1", frame = "Base", units = "mm", sourceSha256,
            firstBody, secondBody, firstHullCount = first.Length, secondHullCount = second.Length,
            toleranceMm, result.Separation, result.Overlap, result.Matches,
            branchActivityChecked = false, posesChecked = false, shapeMatchChecked = false,
            camVerified = false, motionChecked = false
        };
    });
}
