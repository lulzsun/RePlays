namespace RePlays.Classes.RazorTemplates.Components {
    /// <summary>
    ///  What a compression or an upload shows as busy for as long as its request lasts, as selectors
    ///  for htmx: the video's card, and its buttons in the player. The job is "compress" or "upload".
    /// </summary>
    public static class VideoBusy {
        static string Quote(string video) => "\"" + video.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        static string Card(string video) => $".video-card:has(input[name=video][value={Quote(video)}])";
        static string Buttons(string video, string job) => $"#playerElement [data-job={job}][data-video={Quote(video)}]";

        /// <summary> What gets a spinner: the card's corner, and the player's button. </summary>
        public static string Indicator(string video, string job) => $"{Card(video)} .video-busy, {Buttons(video, job)}";

        /// <summary> What cannot be clicked meanwhile: every button that starts this job for this video. </summary>
        public static string Disabled(string video, string job) => $"{Card(video)} [data-job={job}], {Buttons(video, job)}";
    }
}
