// The lowercase namespace keeps the mapped error.type inside the identifier allowlist.
namespace airline.demo
{
    public sealed class BoomException(string message) : System.Exception(message);
}
