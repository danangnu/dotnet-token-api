public class GraphEdgeDto
{
    public int FromUserId { get; set; }
    public int ToUserId { get; set; }
    public decimal Amount { get; set; }
    public bool IsSettled { get; set; } = false;
}

public class CycleOperationDto
{
    // "cancel" = reduce both directions, "push" = transfer along edge, "consolidate" = final single payment
    public string Type { get; set; } = "cancel";
    public int FromUserId { get; set; }
    public int ToUserId { get; set; }
    public decimal Amount { get; set; }
    public string Explain { get; set; } = string.Empty;
}

public class CyclePreviewDto
{
    public string Name { get; set; } = "Cycle";
    public List<GraphEdgeDto> Before { get; set; } = new();
    public List<CycleOperationDto> Steps { get; set; } = new();
    public List<GraphEdgeDto> After { get; set; } = new();
}
