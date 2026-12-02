namespace Acta.Learn.TestsInOneSchema;

public sealed record Echo(string Message);

public sealed record EchoResult(string Message);

public static class EchoJob
{
    [Job("echo")]
    public static EchoResult Handle(Echo input) => new(input.Message);
}
