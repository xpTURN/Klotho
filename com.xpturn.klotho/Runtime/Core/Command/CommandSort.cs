using System.Collections.Generic;

namespace xpTURN.Klotho.Core
{
    /// <summary>
    /// Stable insertion sort for the per-tick command lists, allocation-free on every runtime.
    /// <c>List.Sort(IComparer)</c> allocates on each call (CoreCLR and Mono). The lists are short and arrive
    /// nearly sorted: the buffered commands in order, the predictions appended after them.
    /// </summary>
    internal static class CommandSort
    {
        public static void Sort(List<ICommand> list, IComparer<ICommand> comparer)
        {
            for (int i = 1; i < list.Count; i++)
            {
                var item = list[i];
                int j = i - 1;
                while (j >= 0 && comparer.Compare(list[j], item) > 0)
                {
                    list[j + 1] = list[j];
                    j--;
                }
                list[j + 1] = item;
            }
        }
    }
}
