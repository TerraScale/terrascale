namespace TerraScale.Guest.Abi;

public static partial class AppExports
{
    private static readonly byte[] Response = AbiFrame.Encode("""{"status":200}"""u8, "pong"u8);

    public static partial int Handle()
    {
        GuestAbi.WriteOutput(Response);
        return 0;
    }
}
