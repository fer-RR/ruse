namespace Ruse.App;

internal sealed partial class WebShellController
{
    private sealed class SelfTestContext
    {
        public List<string> Checks { get; } = new();
        public bool Pass { get; set; } = true;

        public void Check(string name, bool condition)
        {
            Checks.Add($"{name}={(condition ? "ok" : "FAIL")}");
            Pass &= condition;
        }
    }
}