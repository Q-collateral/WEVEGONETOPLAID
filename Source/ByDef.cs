using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Verse;

namespace GoneToPlaid
{
    // Something remembered for each kind of thing there is of one sort (each gene, each kind of person ...), found by its number.
    // The game numbers each sort of data from 0 on. When a mod brings a sort of its own that is built on one of the game's (a life story for a race, a gene with extras), those are numbered from 0 as well, so two of them can have the same number.
    // (Things are the exception: the game numbers all of them together at the very end.) So the number is only taken for a place if it is really this one that sits there; the others are looked up.
    public sealed class ByDef<D, V> where D : Def
    {
        readonly D[] who; readonly V[] what; readonly ConcurrentDictionary<D, StrongBox<V>> more = new ConcurrentDictionary<D, StrongBox<V>>();
        public ByDef() { var all = DefDatabase<D>.AllDefsListForReading; who = new D[all.Count]; what = new V[all.Count]; foreach (var d in all) { int i = d.index; if (i < who.Length && who[i] == null) who[i] = d; } }
        public ref V this[D d] { [MethodImpl(MethodImplOptions.AggressiveInlining)] get { int i = d.index; var w = who; if ((uint)i < (uint)w.Length && ReferenceEquals(w[i], d)) return ref what[i]; return ref More(d); } }
        [MethodImpl(MethodImplOptions.NoInlining)] ref V More(D d) => ref more.GetOrAdd(d, _ => new StrongBox<V>()).Value;
        // how many share a number with another one (for the report)
        public int Twice { get { int n = 0; foreach (var d in DefDatabase<D>.AllDefsListForReading) if (d.index >= who.Length || !ReferenceEquals(who[d.index], d)) n++; return n; } }
    }
}
