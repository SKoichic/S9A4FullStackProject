#nullable enable
namespace FreshRoot;

// CN100 stackable/10304001/10304540..69. Choice is the zero-based position
// in the box, not a packet field. The shop cost is separate from the inputs.
internal static class EmpireArenaRecipes
{
    internal sealed record Entry(int Box, int Choice, int Recipe, string Profession,
        int RequiredLevel, int MakingLevel, int Input, int Output, int Material)
    {
        // Input is the source equipment (one piece). Recipe is the drawing.
        // Keep the five additional input stacks in the original STK order.
        internal (int Item, int Count)[] Materials =>
            [(10000224, 1), (10309021, 10), (3262, 1000), (Material, 100), (3155, 50)];
    }

    // [maintain ability] normal, [maintain socket stat] for all 25 rows.
    // No success roll or proficiency policy is inferred by this lookup.
    private static readonly Entry[] Rows =
    [
        new(10304540, 0, 10304545, "cloth", 90, 8, 100050696, 100050697, 3137),
        new(10304540, 1, 10304546, "cloth", 90, 8, 100100608, 100100609, 3137),
        new(10304540, 2, 10304547, "cloth", 90, 8, 100150577, 100150578, 3137),
        new(10304540, 3, 10304548, "cloth", 90, 8, 100200552, 100200553, 3137),
        new(10304540, 4, 10304549, "cloth", 90, 8, 100250571, 100250572, 3137),
        new(10304541, 0, 10304550, "leather", 90, 8, 100060597, 100060598, 3141),
        new(10304541, 1, 10304551, "leather", 90, 8, 100110583, 100110584, 3141),
        new(10304541, 2, 10304552, "leather", 90, 8, 100160524, 100160525, 3141),
        new(10304541, 3, 10304553, "leather", 90, 8, 100210548, 100210549, 3141),
        new(10304541, 4, 10304554, "leather", 90, 8, 100260564, 100260565, 3141),
        new(10304542, 0, 10304555, "larmor", 90, 8, 100070549, 100070550, 3146),
        new(10304542, 1, 10304556, "larmor", 90, 8, 100120542, 100120543, 3146),
        new(10304542, 2, 10304557, "larmor", 90, 8, 100170517, 100170518, 3146),
        new(10304542, 3, 10304558, "larmor", 90, 8, 100220517, 100220518, 3146),
        new(10304542, 4, 10304559, "larmor", 90, 8, 100270513, 100270514, 3146),
        new(10304543, 0, 10304560, "harmor", 90, 8, 100080524, 100080525, 3160),
        new(10304543, 1, 10304561, "harmor", 90, 8, 100130510, 100130511, 3160),
        new(10304543, 2, 10304562, "harmor", 90, 8, 100180478, 100180479, 3160),
        new(10304543, 3, 10304563, "harmor", 90, 8, 100230478, 100230479, 3160),
        new(10304543, 4, 10304564, "harmor", 90, 8, 100280473, 100280474, 3160),
        new(10304544, 0, 10304565, "plate", 90, 8, 100090366, 100090367, 3150),
        new(10304544, 1, 10304566, "plate", 90, 8, 100140361, 100140362, 3150),
        new(10304544, 2, 10304567, "plate", 90, 8, 100190332, 100190333, 3150),
        new(10304544, 3, 10304568, "plate", 90, 8, 100240339, 100240340, 3150),
        new(10304544, 4, 10304569, "plate", 90, 8, 100290352, 100290353, 3150),
    ];

    internal static Entry? Find(long recipe)
    {
        foreach (var row in Rows)
            if (row.Recipe == recipe) return row;
        return null;
    }

    internal static int[] Choices(int box)
    {
        if (box is < 10304540 or > 10304544) return [];
        var result = new int[5];
        foreach (var row in Rows)
            if (row.Box == box) result[row.Choice] = row.Recipe;
        return result;
    }
}
