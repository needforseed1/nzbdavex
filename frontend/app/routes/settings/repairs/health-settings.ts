export function isHealthSettingsValid(config: Record<string, string>): boolean {
    if (!["true", "false"].includes(config["repair.auto-recovery-enabled"] ?? "false")) return false;
    if (!["true", "false"].includes(config["repair.remove-damaged-streams"] ?? "false")) return false;
    if (!["episode", "season-pack"].includes((config["repair.recovery-scope"] ?? "episode").toLowerCase())) return false;
    const connections = config["repair.connections"] ?? "2";
    if (!/^\d+$/.test(connections) || Number(connections) < 1 || Number(connections) > 64) return false;
    const interval = config["repair.interval-days"] ?? "7";
    if (!/^\d+$/.test(interval) || Number(interval) < 1 || Number(interval) > 365) return false;
    const start = config["repair.window.start"] ?? "01:00";
    const end = config["repair.window.end"] ?? "07:00";
    const time = /^([01]\d|2[0-3]):[0-5]\d$/;
    if (!time.test(start) || !time.test(end)) return false;
    if (config["repair.window.enabled"] === "true" && start === end) return false;
    try {
        new Intl.DateTimeFormat("en", { timeZone: config["repair.window.timezone"] ?? "UTC" }).format();
        return true;
    } catch { return false; }
}
