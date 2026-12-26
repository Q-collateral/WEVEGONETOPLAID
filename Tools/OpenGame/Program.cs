// Makes a copy of your own Assembly-CSharp.dll in which the few private parts of the game that the mod reads are marked as public. The compiler needs that; the game itself is not changed, and at run time the mod asks the runtime for access (see Source/OpenGame.cs).
//   dotnet run --project Tools/OpenGame -- <the game's Assembly-CSharp.dll> <where to write the copy> <list of names>
// The copy contains the game's code. Keep it to yourself: it must not be shared or uploaded.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

if (args.Length != 3) { Console.WriteLine("usage: OpenGame <Assembly-CSharp.dll> <copy to write> <members.txt>"); return 1; }
var bytes = File.ReadAllBytes(args[0]); var wanted = new HashSet<string>(File.ReadAllLines(args[2]).Select(x => x.Trim()).Where(x => x != "" && x[0] != '#')); var found = new HashSet<string>();
using var pe = new PEReader(new MemoryStream((byte[])bytes.Clone())); var md = pe.GetMetadataReader(); int start = pe.PEHeaders.MetadataStartOffset;
int At(TableIndex t, EntityHandle h) => start + md.GetTableMetadataOffset(t) + (MetadataTokens.GetRowNumber(h) - 1) * md.GetTableRowSize(t);
void Or(int at, int mask, int value) { int v = BitConverter.ToUInt16(bytes, at); v = v & ~mask | value; bytes[at] = (byte)v; bytes[at + 1] = (byte)(v >> 8); }
string Name(TypeDefinitionHandle h) { var t = md.GetTypeDefinition(h); string n = md.GetString(t.Name); var outer = t.GetDeclaringType(); return outer.IsNil ? (t.Namespace.IsNil || md.GetString(t.Namespace) == "" ? n : md.GetString(t.Namespace) + "." + n) : Name(outer) + "+" + n; }
foreach (var h in md.TypeDefinitions)
{
    var t = md.GetTypeDefinition(h); string name = Name(h); bool nested = !t.GetDeclaringType().IsNil;
    if (wanted.Contains(name)) { found.Add(name); Or(At(TableIndex.TypeDef, h), 7, nested ? 2 : 1); }
    foreach (var f in t.GetFields()) { string n = name + "::" + md.GetString(md.GetFieldDefinition(f).Name); if (wanted.Contains(n)) { found.Add(n); Or(At(TableIndex.Field, f), 7, 6); } }
    foreach (var m in t.GetMethods()) { string n = name + "::" + md.GetString(md.GetMethodDefinition(m).Name); if (wanted.Contains(n)) { found.Add(n); Or(At(TableIndex.MethodDef, m) + 6, 7, 6); } }
}
File.WriteAllBytes(args[1], bytes); Console.WriteLine($"{found.Count} of {wanted.Count} names opened, written to {args[1]}");
foreach (var n in wanted.Where(x => !found.Contains(x)).OrderBy(x => x)) Console.WriteLine("not found in this version of the game: " + n);
return found.Count == wanted.Count ? 0 : 2;
