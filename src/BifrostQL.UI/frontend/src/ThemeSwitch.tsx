import { useRef, type KeyboardEvent } from 'react';
import { useThemePreference } from './hooks/useTheme';
import { THEME_PREFERENCES, type ThemePreference } from './lib/theme';

const LABELS: Record<ThemePreference, string> = { system: 'System', light: 'Light', dark: 'Dark' };
const TITLES: Record<ThemePreference, string> = {
  system: 'Follow the operating system’s light or dark setting',
  light: 'Always use the light theme',
  dark: 'Always use the dark theme',
};

/**
 * The theme switch (System, Light or Dark), in the editor header and on every
 * screen before connecting (App.tsx themeBar). A radio group, so it is one
 * Tab stop (on the checked option) and the arrow keys move and choose, the way
 * a native radio group works. The choice applies at once and persists.
 */
export function ThemeSwitch() {
  const [preference, setPreference] = useThemePreference();
  const buttons = useRef<Partial<Record<ThemePreference, HTMLButtonElement | null>>>({});

  const choose = (next: ThemePreference) => {
    setPreference(next);
    buttons.current[next]?.focus();
  };

  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    const index = THEME_PREFERENCES.indexOf(preference);
    const last = THEME_PREFERENCES.length - 1;
    let next: number | null = null;
    if (event.key === 'ArrowRight' || event.key === 'ArrowDown') next = index === last ? 0 : index + 1;
    else if (event.key === 'ArrowLeft' || event.key === 'ArrowUp') next = index === 0 ? last : index - 1;
    else if (event.key === 'Home') next = 0;
    else if (event.key === 'End') next = last;
    if (next === null) return;
    event.preventDefault();
    choose(THEME_PREFERENCES[next]);
  };

  return (
    <div className="bifrost-theme-switch" role="radiogroup" aria-label="Colour theme" onKeyDown={onKeyDown}>
      {THEME_PREFERENCES.map((option) => {
        const checked = option === preference;
        return (
          <button
            key={option}
            ref={(el) => { buttons.current[option] = el; }}
            type="button"
            role="radio"
            aria-checked={checked}
            tabIndex={checked ? 0 : -1}
            title={TITLES[option]}
            className="bifrost-theme-switch__option"
            onClick={() => choose(option)}
          >
            {LABELS[option]}
          </button>
        );
      })}
    </div>
  );
}
