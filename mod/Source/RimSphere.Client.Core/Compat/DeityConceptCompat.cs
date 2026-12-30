using RimWorld;
using Verse;
using Verse.Grammar;

namespace RimSphere.Client.Compat;

// These additions can be chosen for a randomly generated deity, including
// when a visitor builds the same world as the host. Some versions ship no
// concept at all. Preserve mod-provided translations and use the actual
// loaded label only for the missing rule.
internal static class DeityConceptCompat
{
    internal static void Install()
    {
        if (!ModsConfig.IdeologyActive) return;
        foreach (var name in new[] { "OAGene_TerritorialHegemony", "Rabbitish_Ideolaw" })
        {
            var meme = DefDatabase<MemeDef>.GetNamedSilentFail(name);
            if (meme == null || string.IsNullOrWhiteSpace(meme.label)) continue;
            try
            {
                var rules = meme.generalRules;
                if (rules == null)
                {
                    rules = new RulePack();
                    // Native XML loading normally snapshots the untranslated
                    // strings here. This pack was missing from the definition.
                    rules.PostLoad();
                    meme.generalRules = rules;
                }
                AddMissing(rules.Rules, meme.label);
                AddMissing(rules.UntranslatedRules, meme.label);
            }
            catch (Exception e)
            {
                Log.WarningOnce($"[RimSphere] 无法补全 {name} 神名规则：{e.Message}", 506340);
            }
        }
    }

    private static void AddMissing(List<Rule> rules, string label)
    {
        if (!rules.Any(r => r.keyword == "memeConcept"))
            rules.Add(new Rule_String("memeConcept", label));
    }
}
