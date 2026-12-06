using System;
using Dalamud.Configuration;

namespace vfaux;

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 0;

    // 預設 false＝原本的求解策略。
    public bool FindSwordsFirst = false;
}
