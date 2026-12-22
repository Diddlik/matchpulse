namespace MatchPulse;

/// <summary>Tray texts in German and English. The main window has its own texts in <c>ui/js/i18n.js</c>.</summary>
static class Ui
{
    static readonly Dictionary<string, (string De, string En)> Texts = new()
    {
        ["Open"] = ("MatchPulse öffnen", "Open MatchPulse"),
        ["Exit"] = ("Beenden", "Exit"),
        ["ConfigInvalid"] = ("Die Konfigurationsdatei ist ungültig; es gelten die Standardeinstellungen. Speichern in den Einstellungen überschreibt sie.",
            "The config file is invalid; defaults apply. Saving in Settings overwrites it."),
        ["SinkFailed"] = ("Ein Ziel hat ein Ereignis nicht angenommen. Klicken für Details.", "A target did not accept an event. Click for details."),
        ["CaptureFailed"] = ("Die Bildschirmaufnahme ist fehlgeschlagen und wird wiederholt.", "Screen capture failed and is being retried."),
        ["NoPicture"] = ("MatchPulse bekommt kein Bild vom Spiel. Stelle BF6 auf randloses Fenster oder starte BF6 neu.", "MatchPulse gets no picture of the game. Set BF6 to borderless or restart BF6."),
        ["ObsNoPicture"] = ("MatchPulse bekommt von der OBS Virtual Camera kein Bild. Starte OBS und die virtuelle Kamera neu.", "MatchPulse gets no picture from the OBS Virtual Camera. Restart OBS and the virtual camera."),
        ["SwitchedToObsCamera"] = ("Bildquelle: OBS Virtual Camera", "Picture source: OBS Virtual Camera"),
        ["MqttFailed"] = ("MQTT: Ereignis nicht gesendet. Klicken für Details.", "MQTT: an event was not sent. Click for details."),
        ["WledFailed"] = ("WLED hat eine Regel nicht ausgeführt. Klicken für Details.", "WLED did not run a rule. Click for details."),
        ["HueFailed"] = ("Hue hat eine Regel nicht ausgeführt. Klicken für Details.", "Hue did not run a rule. Click for details."),
        ["SoundFailed"] = ("Ein Sound konnte nicht abgespielt werden. Klicken für Details.", "A sound could not be played. Click for details."),
        ["ObsFailed"] = ("OBS hat eine Regel nicht ausgeführt. Klicken für Details.", "OBS did not run a rule. Click for details."),
        ["UpdateAvailable"] = ("Eine neue Version von MatchPulse ist verfügbar. Klicken für Details.", "A new version of MatchPulse is available. Click for details."),
        ["UpdateTitle"] = ("MatchPulse-Update verfügbar", "MatchPulse update available"),
        ["UpdateVersions"] = ("Version {0} → {1}", "Version {0} → {1}"),
        ["UpdateInstall"] = ("Installieren", "Install"),
        ["UpdateLater"] = ("Später", "Later"),
        ["UpdateNoNotes"] = ("Keine Versionshinweise verfügbar.", "No release notes available."),
        ["UpdateNotesIncomplete"] = ("Die Versionshinweise sind möglicherweise unvollständig.", "The release notes may be incomplete."),
        ["UpdateReleasePage"] = ("Release-Seite öffnen", "Open release page"),
        ["Updated"] = ("MatchPulse wurde auf Version {0} aktualisiert.", "MatchPulse was updated to version {0}."),
        ["AlreadyUpdatedTitle"] = ("Neu in MatchPulse", "What's new in MatchPulse"),
        ["UpdateClose"] = ("Schließen", "Close"),
        ["Active"] = ("Aktiv", "Active"),
        ["Activated"] = ("MatchPulse aktiviert", "MatchPulse activated"),
        ["Deactivated"] = ("MatchPulse deaktiviert", "MatchPulse deactivated"),
        ["Paused"] = ("pausiert", "paused"),
        ["CaptureSource"] = ("Bildquelle", "Picture source"),
        ["Source_windows"] = ("Windows-Bildschirmaufnahme", "Windows screen capture"),
        ["Source_obsVirtualCamera"] = ("OBS Virtual Camera", "OBS Virtual Camera"),
        ["Source_gameCapture"] = ("Spielaufnahme (ohne OBS Studio)", "Game capture (without OBS Studio)"),
        ["Source_gameCapture_off"] = ("Noch nicht verfügbar: kein für BF6 freigegebener Anbieter.", "Not available yet: no provider approved for BF6."),
        [nameof(TrayState.GameNotRunning)] = ("Spiel läuft nicht", "Game not running"),
        [nameof(TrayState.GameRunning)] = ("Spiel läuft", "Game running"),
        [nameof(TrayState.MatchRunning)] = ("Match läuft", "Match running"),
        ["MatchEnded"] = ("Match beendet", "Match ended"),
        ["Victory"] = ("Sieg", "Victory"),
        ["Defeat"] = ("Niederlage", "Defeat"),
        ["Kills"] = ("Kills", "Kills"),
    };

    public static string T(string language, string key) => language == "de" ? Texts[key].De : Texts[key].En;
}
