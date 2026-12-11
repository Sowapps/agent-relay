using AgentRelay.Infrastructure;

namespace AgentRelay.Windows;

internal static class GitHubCredentialCommand
{
    internal static int Run(string[] arguments)
    {
        if (arguments.Length != 3 || arguments[1] != "--public-key")
            throw new ArgumentException("Supply only --public-key <PEM file>. Provide the credential privately on standard input.");
        var key = File.ReadAllText(arguments[2]);
        var secret = new char[446];
        try
        {
            var length = 0;
            while (true)
            {
                var input = Console.IsInputRedirected ? Console.In.Read() : Console.ReadKey(intercept: true).KeyChar;
                if (input is -1 or '\r' or '\n') break;
                if (input == '\b' && !Console.IsInputRedirected)
                {
                    if (length > 0) secret[--length] = '\0';
                    continue;
                }
                if (length == secret.Length) throw new ArgumentException("The GitHub credential exceeds the supported size.");
                secret[length++] = (char)input;
            }
            Console.WriteLine(ProjectGitHubCredential.Seal(key, secret.AsSpan(0, length)));
            return 0;
        }
        finally { Array.Clear(secret); }
    }
}
