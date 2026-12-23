// A marker for components whose results depend on the Heron SRS. Set SRS recomputes every component that has it when
// the SRS is updated (see SetSRS.ExpireSrsComponents), so a new component only needs ": IUsesHeronSrs" on its class
// to be kept up to date, instead of being added to a list of names.

namespace Heron
{
    public interface IUsesHeronSrs { }
}
