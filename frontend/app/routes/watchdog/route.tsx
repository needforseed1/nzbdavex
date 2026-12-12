import { redirect } from "react-router";

// Watchdog activity is now unified into the Queue page. Keep /watchdog as a
// clean redirect so existing bookmarks and external links continue to work.
export async function loader() {
    return redirect("/queue");
}

export default function WatchdogRedirect() {
    return null;
}
