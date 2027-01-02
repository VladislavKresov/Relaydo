namespace Relaydo.ViewModels

open System.Threading.Tasks

/// What view models need from the window: pickers, opening folders, notifications.
/// The view provides it once it is attached (MainView); null in the designer.
type IUiServices =
    /// Local paths of the picked files (empty when cancelled or when the platform gives no local paths).
    abstract PickFilesAsync: title: string -> Task<string list>
    abstract PickFolderAsync: title: string * share: bool -> Task<string option>
    /// Opens a folder in the system file manager.
    abstract Reveal: path: string -> unit
    abstract IsActive: bool
    /// A short in-app notification.
    abstract Notify: title: string * message: string -> unit
