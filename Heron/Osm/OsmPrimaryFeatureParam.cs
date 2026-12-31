// The input of Import OSM that picks which primary features to keep.  It is a normal number input with one addition: its right-click menu lists
// all the primary features with a tick box, so several can be on at once.  The ticks are only another way to fill in the numbers that are stored in
// the input itself, so they are saved with the definition, and Undo works on them.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Parameters;
using Grasshopper.Kernel.Types;
using Heron.Osm;

namespace Heron
{
    public class OsmPrimaryFeatureParam : Param_Integer
    {
        // True if a tick was changed while the list stays open.  The import then runs once, when the list closes
        private bool _waiting;

        /// <summary>The numbers stored in the input.  A wire, if there is one, is used instead of these.</summary>
        private List<int> Stored => PersistentData.NonNulls.Select(n => n.Value).ToList();

        /// <summary>
        /// Grasshopper calls this to add "Manage Integer collection".  Our list goes right below it, in a section of its own.
        /// The items after it, such as Clear values, start with a line of their own.
        /// </summary>
        protected override void Menu_AppendManageCollection(ToolStripDropDown menu)
        {
            base.Menu_AppendManageCollection(menu);
            Menu_AppendSeparator(menu);
            AppendList(menu);
        }

        /// <summary>Adds the list of primary features with their tick boxes.</summary>
        private void AppendList(ToolStripDropDown menu)
        {
            // With a wire connected the stored numbers do nothing, so the list is gray
            bool free = SourceCount == 0;
            var stored = Stored;
            ToolStripMenuItem list = Menu_AppendItem(menu, free ? OsmPrimaryFeatures.PickText : OsmPrimaryFeatures.PickText + " (disconnect the wire first)");
            list.Enabled = free;

            ToolStripMenuItem all = null;
            var ticks = new List<ToolStripMenuItem>();
            // Nothing ticked means that everything comes in, which is what this first item does
            all = Menu_AppendItem(list.DropDown, OsmPrimaryFeatures.AllText, (sender, e) =>
            {
                Store(new List<int>());
                Show(all, ticks);
            }, free, stored.Count == 0);
            Menu_AppendSeparator(list.DropDown);
            foreach (var c in OsmPrimaryFeatures.All)
            {
                int number = c.Number;
                ToolStripMenuItem tick = Menu_AppendItem(list.DropDown, number + " = " + c.Name, (sender, e) =>
                {
                    // Turn this one on or off and leave the others as they are
                    var numbers = Stored;
                    if (numbers.RemoveAll(n => n == number) == 0) numbers.Add(number);
                    Store(numbers.OrderBy(n => n).ToList());
                    Show(all, ticks);
                }, free, stored.Contains(number));
                tick.Tag = number;
                ticks.Add(tick);
            }

            // Mac menus always close after a click, so there it takes a right-click for each one
            if (free && KeepsOpen) KeepOpen(menu, list.DropDown);
        }

        private static bool KeepsOpen => Rhino.Runtime.HostUtils.RunningOnWindows;

        /// <summary>Stores the numbers, with one step in Undo.</summary>
        private void Store(List<int> numbers)
        {
            // Grasshopper's own SetPersistentData adds to a list that is there already, so the old numbers are removed first
            RecordPersistentDataEvent(OsmPrimaryFeatures.PickText);
            PersistentData.Clear();
            foreach (int n in numbers) PersistentData.Append(new GH_Integer(n));
            OnObjectChanged(GH_ObjectEventType.PersistentData);
            if (KeepsOpen) _waiting = true;
            else ExpireSolution(true);
        }

        /// <summary>Makes the ticks in a list that is still open match the stored numbers.</summary>
        private void Show(ToolStripMenuItem all, List<ToolStripMenuItem> ticks)
        {
            var stored = Stored;
            all.Checked = stored.Count == 0;
            foreach (var tick in ticks) tick.Checked = stored.Contains((int)tick.Tag);
        }

        /// <summary>
        /// Keeps the list open on Windows while its items are clicked.  Clicking somewhere else or pressing Esc still closes it.
        /// Both menus are asked to close after a click: the list itself and the menu it hangs on.
        /// </summary>
        private void KeepOpen(ToolStripDropDown menu, ToolStripDropDown list)
        {
            list.Closing += (sender, e) => { if (e.CloseReason == ToolStripDropDownCloseReason.ItemClicked) e.Cancel = true; };
            menu.Closing += (sender, e) =>
            {
                // The other items of the menu, such as Manage Integer collection, have to close it as usual
                if (e.CloseReason == ToolStripDropDownCloseReason.ItemClicked && list.Visible && list.Bounds.Contains(Cursor.Position)) e.Cancel = true;
            };
            list.Closed += (sender, e) =>
            {
                if (!_waiting) return;
                _waiting = false;
                ExpireSolution(true);
            };
        }

        public override GH_Exposure Exposure => GH_Exposure.hidden;

        public override Guid ComponentGuid => new Guid("A7D3F0B2-5E16-4C89-9B47-2F8C61D0E35A");
    }
}
