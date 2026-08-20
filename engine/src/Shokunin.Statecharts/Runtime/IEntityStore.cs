using System.Collections.Generic;

namespace Shokunin.Statecharts.Runtime;

public interface IEntityStore
{
    EntityInstance? Load(string id);
    void Create(EntityInstance entity);
    void Save(EntityInstance entity);                 // requires entity.Seq == stored.Seq; advances to Seq+1
    void AppendLog(TransitionRecord record);
    IReadOnlyList<TransitionRecord> Log(string id);
}
