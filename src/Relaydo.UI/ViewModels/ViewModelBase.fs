namespace Relaydo.ViewModels

open CommunityToolkit.Mvvm.ComponentModel

[<AbstractClass>]
type ViewModelBase() =
    inherit ObservableObject()

    /// OnPropertyChanged is protected, so F# closures can't call it; this can.
    member internal this.Notify(propertyName: string) = this.OnPropertyChanged(propertyName)
