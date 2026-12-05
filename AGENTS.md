# Repository instructions

- App: cross-platform Avalonia/.NET 10 in `CollimationCircles\CollimationCircles.csproj`; use MVVM (CommunityToolkit), DI, and existing project patterns. Other repository projects are separate tools.
- Keep changes surgical; preserve existing file encoding/line endings. Do not add unrelated fixes or temporary files.

## UI and localization

- Never hardcode user-visible text, including notifications and dialogs. Use `DynamicResource Text.Name` in XAML and the existing resource service in C#.
- Language resources are `CollimationCircles\Resources\Lang\{en-US,sl-SI,de-DE,fr-FR}.axaml`. Add every new key, translated, to all four; keep key sets identical and verify references. Remove keys made unused by your change.
- Literals are allowed for logs, logged-only exceptions, protocol/internal values, language endonyms, and the `JSON` filter label. Never branch on translated text.
- Use `INotificationService`. In `MainView.axaml.cs`, initialize it before `InitializeComponent()`.

## Implementation

- Follow existing C# style; use MVVM/DI, not view code-behind. Use Avalonia styles and dynamic resources; avoid hardcoded theme values and absolute layout.
- Only create/use screen capture when `ScreenCaptureBackendFactory.IsSupported`; handle the selected camera as nullable.
- `README.md` must not mention unsupported VLC or UVC cameras; keep feature and platform setup guidance accurate.

## Verification

- Build the app with `dotnet build CollimationCircles\CollimationCircles.csproj --no-restore` (no test project). Prefer the CLI build if Visual Studio reports source-generator cascades; fix the underlying error.
- For resource changes, verify all four key sets match and every referenced key exists. Keep searches/build output scoped and concise; exclude generated/build output and unrelated projects.
