using System.Collections.Generic;

namespace Heron.Osm
{
    /// <summary>
    /// Example queries for Get REST OSM's right-click menu.  Each explains itself in comments, which the server skips.  They also work on
    /// https://overpass-turbo.eu, which writes the boundary the same way: {{bbox}}.
    /// </summary>
    internal static class OverpassExamples
    {
        private const string First = "[out:xml][timeout:60];   // an .osm file, in at most 60 seconds\n";
        private const string Last = "(._;>;);   // add the points that lines and areas are made of\nout;       // send it\n";

        public static readonly IReadOnlyList<(string Name, string Query)> All = new[]
        {
            ("Buildings with their parts",
                First +
                "// nwr means points, lines and groups.  ({{bbox}}) is the Boundary.\n" +
                "(\n" +
                "  nwr[\"building\"]({{bbox}});        // whole buildings\n" +
                "  nwr[\"building:part\"]({{bbox}});   // their detailed parts\n" +
                ")->.b;   // call all of these b\n" +
                "// add the groups that say which parts belong together\n" +
                "(.b; rel(bw.b)[\"type\"=\"building\"];);\n" + Last),
            ("Roads",
                First +
                "// way means lines.  Add or take out a kind of road between the | signs.\n" +
                "way[\"highway\"~\"^(motorway|trunk|primary|secondary|tertiary|residential)$\"]({{bbox}});\n" + Last),
            ("Parks and water",
                First +
                "// wr means lines and groups.  Large lakes and parks are groups.\n" +
                "(\n" +
                "  wr[\"leisure\"~\"^(park|garden)$\"]({{bbox}});\n" +
                "  wr[\"natural\"=\"water\"]({{bbox}});\n" +
                "  way[\"waterway\"]({{bbox}});   // rivers and streams\n" +
                ");\n" + Last),
            ("Everything in the Boundary",
                First +
                "// No [\"...\"] here, so nothing is left out.  Use a small Boundary.\n" +
                "nwr({{bbox}});\n" + Last),
            ("One landmark by its name",
                First +
                "// Write the name as it is on openstreetmap.org.\n" +
                "nwr[\"name\"=\"Coit Tower\"]({{bbox}});\n" + Last),
        };
    }
}
