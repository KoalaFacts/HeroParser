---
name: check-ci-ready
description: Run full CI-equivalent checks locally before pushing
disable-model-invocation: true
---

# Check CI Readiness

Run the same checks that CI enforces, in order. Stop on first failure.

## Steps

1. **Format check**:
```bash
dotnet format --verify-no-changes
```
If this fails, run `dotnet format` to fix, then report what changed.

2. **Build** (Release, like CI):
```bash
dotnet build -c Release
```

3. **Unit tests**:
```bash
dotnet test --project tests/HeroParser.Tests -c Release --no-build -- --filter-trait Category=Unit
```

4. **Integration tests**:
```bash
dotnet test --project tests/HeroParser.Tests -c Release --no-build -- --filter-trait Category=Integration
```

5. **Source generator tests**:
```bash
dotnet test --project tests/HeroParser.Generators.Tests -c Release --no-build
```

6. **Console engine tests**:
```bash
dotnet test --project tests/HeroParser.Console.Tests -c Release --no-build
```

7. **AOT compatibility tests**:
```bash
dotnet run --project tests/HeroParser.AotTests -c Release -f net11.0
```

8. **Docs check** (Node 24+):
```bash
node --test .github/scripts/tests/check-docs.test.ts
node .github/scripts/check-docs.ts
```

9. **Docs examples compile** (Node 24+ and the .NET SDK):
```bash
node --test .github/scripts/tests/check-doc-snippets.test.ts
node .github/scripts/check-doc-snippets.ts
```

10. Report a summary: which steps passed, which failed, and any warnings.
