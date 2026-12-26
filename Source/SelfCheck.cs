using System.Diagnostics;

namespace GoneToPlaid
{
    // This mod compares some of its answers with the game's own slow way during play. On a usual map that takes a hundredth of a millisecond. On 7000 x 7000 the game walks over 360,000 areas to say "can't be reached": 70 ms, and the first 200 answers of each kind were all compared.
    // Those were most of the stutters of the night run of 26 December (one tick of 528 ms, 380 of them comparing). Now each kind has a purse: after a comparison that took x ms the next one has to wait 1,000 x as long (0.1% of the time), so big maps are compared as well, only not as often.
    public sealed class SelfCheck
    {
        public const int Rest = 1000; long next, began; public long done, putOff, ticks, longest; public readonly string what;
        public SelfCheck(string what) => this.what = what;
        public static bool Always;       // tests
        // may it be compared now? Then End() has to be called afterwards
        public bool May() { long now = Stopwatch.GetTimestamp(); if (!Always && now < next) { putOff++; return false; } began = now; return true; }
        public void End() { long now = Stopwatch.GetTimestamp(), took = now - began; done++; ticks += took; if (took > longest) longest = took; next = now + took * Rest; }
        public void Zero() { done = putOff = ticks = longest = 0; }
        public string Report() => $"{what} {done:N0} times in {ticks * 1000.0 / Stopwatch.Frequency:N0} ms (longest {longest * 1000.0 / Stopwatch.Frequency:0.0}), left out {putOff:N0}";
        public static readonly SelfCheck Walled = new SelfCheck("walled off"), Both = new SelfCheck("from both ends"), Early = new SelfCheck("walled off at once"), Near = new SelfCheck("something near"), Rooms = new SelfCheck("large rooms"), Mourning = new SelfCheck("mourning"), Names = new SelfCheck("names"), People = new SelfCheck("people");
        public static void ZeroAll() { foreach (var c in new[] { Walled, Both, Early, Near, Rooms, Mourning, Names, People }) c.Zero(); }
        public static string ReportAll() => "compared with the game while playing: " + string.Join("; ", Walled.Report(), Both.Report(), Early.Report(), Near.Report(), Rooms.Report(), Mourning.Report(), Names.Report(), People.Report());
    }
}
