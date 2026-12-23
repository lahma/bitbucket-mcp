# The server project

This is the only production project (D1); its internals are open to the test project through
`InternalsVisibleTo`. The assembly is `bitbucket-mcp` and the root namespace `Bitbucket.Mcp` (D2).

A change is visible to users through three places: the environment variables read in
`Configuration/BitbucketMcpOptions.cs`, which are the whole configuration surface, the results shaped
in `Tools/Models/`, and the errors composed in `Tools/ToolErrors.cs`. `README.md` describes all three.

`Http/`, `Authentication/` and `Tools/` have an `AGENTS.md` of their own. `Pipelines/LogReducer.cs`
belongs with D19 in `Http/`.

## Decisions

- **D3: a bare `ServiceCollection`**, not `Host.CreateApplicationBuilder`. It keeps configuration
  providers, metrics and lifetime handling out of the cold start. The SDK registers `McpServer` as a
  singleton, so `GetRequiredService<McpServer>().RunAsync()` is all the hosting there is, which is also
  the shape of the SDK's own AOT test app. `PosixSignalRegistration` handles SIGINT and SIGTERM.
- **D6: our `JsonSerializerContext` comes first in the `TypeInfoResolverChain`**, the SDK's resolver
  second. The first match wins, so this order gives the same result under JIT and AOT.
  `BitbucketWireJsonContext` (Bitbucket's snake_case) never joins that chain; it serves the HTTP client
  alone.
- **D7: `JsonSerializerIsReflectionEnabledByDefault=false` in the server and the test project.** A type
  missing its `[JsonSerializable]` then fails in `dotnet test`, not only after an AOT publish.
- **D8: tool methods are static**, with `BitbucketApiClient` and `BitbucketMcpOptions` as plain
  parameters. The SDK binds them from DI (`IServiceProviderIsService`) and leaves them out of the
  schema. No instance is activated per call, and a test can call the method directly.
- **D15: `login`, `logout` and `status` are modes of the same binary**, dispatched on argv with
  hand-rolled parsing. No arguments means the stdio server. The CLI modes never speak the protocol, so
  they may write to stdout.
