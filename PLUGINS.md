# Tide plugins (declarative only)

A plugin is a folder in `<Tide data>/Plugins/` containing `plugin.json`.
Tide **never runs plugin code**: no DLLs, scripts or executables are
loaded, and a manifest cannot name a program to run.

```json
{
  "id": "my-plugin",
  "name": "My Plugin",
  "version": "1.0",
  "description": "What it does",
  "actions": [
    { "id": "hello", "label": "Say hello", "hook": "manual",
      "command": "show-message", "argument": "Hello from my plugin" },
    { "id": "site", "label": "Open site", "hook": "manual",
      "command": "open-url", "argument": "https://example.com/" }
  ]
}
```

- Hooks: `manual` (Platform page button + tray menu), `onStartup`,
  `onSettingsOpen`. Automatic hooks may only run `show-message`,
  `open-notifications` and `open-help`, at most 5 actions per hook,
  and an automatic `show-message` only adds a notification (no
  dialog). `launch-player`/`launch-studio` ask for confirmation
  naming the plugin first, because the button label is
  plugin-controlled.
- Commands: `open-settings`, `open-notifications`, `open-help`,
  `launch-player`, `launch-studio`, `show-message`, `open-url`
  (plain public https only — no userinfo, no loopback/private/local
  targets; Tide shows the exact URL and asks first).
- Limits: manifest <= 64 KiB, <= 20 actions, ids are
  `[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}`. Invalid plugins are listed on the
  Platform page with the reason and never run.
- Enable/disable per plugin on the Platform page. Installing is a
  manual folder copy; there is no plugin store and nothing downloads.
