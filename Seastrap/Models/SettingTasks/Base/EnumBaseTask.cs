namespace Seastrap.Models.SettingTasks.Base
{
    public abstract class EnumBaseTask<T> : BaseTask where T : struct, Enum
    {
        private T _originalState = default!;

        private T _newState = default!;

        public virtual T OriginalState
        {
            get => _originalState;

            set
            {
                _originalState = value;
                _newState = value;
            }
        }

        public virtual T NewState
        {
            get => _newState;

            set
            {
                _newState = value;

                if (Changed)
                    App.PendingSettingTasks[Name] = this;
                else
                    App.PendingSettingTasks.Remove(Name);
            }
        }

        public override bool Changed => !_newState.Equals(OriginalState);

        // materialised once: a deferred OrderBy would re-run the
        // reflection on every enumeration by the settings UI
        public IEnumerable<T> Selections { get; private set; }
            = Enum.GetValues(typeof(T)).Cast<T>().OrderBy(x =>
                {
                    var members = x.GetType().GetMember(x.ToString());
                    var attributes = members.Length == 0
                        ? Array.Empty<object>()
                        : members[0].GetCustomAttributes(typeof(EnumSortAttribute), false);

                    if (attributes.Length > 0)
                    {
                        var attribute = (EnumSortAttribute)attributes[0];
                        return attribute.Order;
                    }

                    return 0;
                }).ToList();

        public EnumBaseTask(string prefix, string name) : base(prefix, name) { }
    }
}
