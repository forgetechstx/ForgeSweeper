using OSCleaner.Core;

internal sealed class FakeRecycleBackend : IRecycleBinBackend
{
    public RecycleBinDrive Drive = new(@"C:\", "fixture-user|fixture-volume", 3, 100);
    public int EmptyCalls, ResultCode;
    public string? RequestedRoot;
    public bool LeaveItems;
    public Action? BeforeNativeRead, AfterEntry;
    public bool FailPreview;
    public IReadOnlyList<RecycleBinDrive> Preview() => FailPreview ? throw new IOException("Fixture preview failure") : new[] { Drive };
    public RecycleBinDrive Read(string root) => Drive;
    public int Empty(RecycleBinDrive expected, nint parent, Action beforeNativeEntry)
    {
        BeforeNativeRead?.Invoke();
        RecycleBinEngine.AssertSame(expected, Read(expected.Root));
        beforeNativeEntry();
        EmptyCalls++; RequestedRoot = expected.Root;
        AfterEntry?.Invoke();
        if (!LeaveItems) Drive = Drive with { Items = 0, Bytes = 0 };
        return ResultCode;
    }
}
