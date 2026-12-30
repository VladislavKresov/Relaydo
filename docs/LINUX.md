# Relaydo для Ubuntu x86_64

В этом предрелизе обновляется только Ubuntu. Для подключения можно оставить Windows и Android на alpha.17.

## Первый запуск

1. Скачайте `Relaydo-…-linux-x64.tar.gz` из раздела **Assets** и распакуйте в постоянную папку, доступную вам для записи. Если используете alpha.17, сначала закройте её. Текущий профиль, настройки и сопряжения находятся отдельно от приложения.
2. Запустите файл `Relaydo` из распакованной папки. Установка .NET и права администратора для запуска не нужны.
3. Откройте **Настройки → Рабочий стол → Создать ярлык на рабочем столе**. Если Ubuntu попросит подтверждение, щёлкните ярлык правой кнопкой и выберите **Разрешить запуск**. После перемещения программы создайте ярлык ещё раз.

В Linux alpha.17 нет встроенного обновления. Начиная с alpha.18 Relaydo проверяет версии при запуске. Нажмите **Настройки → Обновления Relaydo → Скачать и перезапустить**, чтобы установить новую версию. Можно отключить автоматическую проверку или получение предрелизов. Для пакета проверяются размер и SHA-256 по данным GitHub.

## Удалённый рабочий стол

1. Подключите доверенное устройство. На управляющем устройстве откройте карточку Ubuntu и нажмите **Запросить управление ПК**. Если достаточно только изображения, выберите **Запросить просмотр экрана**.
2. Проверьте имя и код устройства на Ubuntu. Разрешите подключение в Relaydo. В **Wayland** выберите экран и подтвердите доступ в системном диалоге. При управлении дайте доступ и к мыши, и к клавиатуре. Сохранённое разрешение Relaydo пропускает только запрос самого приложения. Системное подтверждение нужно для каждого сеанса.
3. Для завершения нажмите **Остановить** на панели показа либо завершите подключение с клиента. Для следующего зрителя Wayland откроет отдельный запрос. В **X11** передаётся основной экран.

При подключении с Ubuntu щёлкните по удалённому экрану для передачи ввода. Если локальная система перехватывает сочетание, используйте панель клавиш Relaydo. В этой версии Linux передаёт изображение в JPEG до Full HD без звука.

В **Настройках** на Ubuntu показана доступность удалённого рабочего стола. Если в сеансе GNOME Wayland показ недоступен, проверьте компоненты системы. Для установки недостающих пакетов выполните

```bash
sudo apt install xdg-desktop-portal xdg-desktop-portal-gnome pipewire gstreamer1.0-pipewire gstreamer1.0-plugins-base
```

Перезапустите Relaydo. Если системный диалог не появился после установки портала, выйдите из сеанса Ubuntu и войдите снова.

## Ubuntu x86_64 · English

Extract the Linux x64 tarball to a permanent, writable folder and run `Relaydo`. Upgrade alpha.17 manually once. Future versions are checked at startup and installed when you choose **Settings → Download and restart**. Under **Settings → Desktop**, create a shortcut and choose **Allow Launching** in Ubuntu if prompted.

Open the Ubuntu device card on a paired device and request viewing or control. Approve the request in Relaydo. On Wayland, select the screen and grant system access for each session. For control, allow both keyboard and pointer. Click **Stop** on the host to end sharing. X11 shares the primary monitor. Linux hosts send JPEG video up to Full HD without audio.