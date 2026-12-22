using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Sparkie.App.ViewModels;

/// <summary>Base class for model-backed view models that write through to their model and notify on change.</summary>
public abstract class ViewModelBase : ObservableObject
{
    protected void Set<T>(T current, T value, Action<T> assign, string[]? alsoChanged = null, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(current, value))
        {
            return;
        }

        assign(value);
        OnPropertyChanged(property);
        foreach (var other in alsoChanged ?? [])
        {
            OnPropertyChanged(other);
        }

        OnModelChanged(property);
    }

    protected virtual void OnModelChanged(string? propertyName) => OnModelChanged();

    protected virtual void OnModelChanged()
    {
    }
}
