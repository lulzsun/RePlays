import i18n from 'i18next';
import XHR from 'i18next-http-backend';
import { initReactI18next } from 'react-i18next';
import * as locales from './locales';

type Translation = { [key: string]: string };

type Translations = {
  [key: string]: { translation: Translation };
};

// Native names, so each one can be found from any language
export const languages = [
  { code: 'en', name: 'English' },
  { code: 'de', name: 'Deutsch' },
  { code: 'es', name: 'Español' },
  { code: 'fr', name: 'Français' },
  { code: 'it', name: 'Italiano' },
  { code: 'pt', name: 'Português' },
  { code: 'ru', name: 'Русский' },
] as const;

export const getLanguageName = (code: any) => {
  const language = languages.find((lang) => lang.code === code);
  return language ? language.name : 'English';
}

const typedTranslations: Translations = locales;

const resources: Translations = Object.keys(typedTranslations).reduce((acc, key) => {
  acc[key] = typedTranslations[key];
  return acc;
}, {} as Translations);

i18n
  .use(XHR)
  .use(initReactI18next)
  .init({
    debug: false,
    // replaced by the saved setting in App.tsx
    lng: 'en',
    fallbackLng: 'en',
    interpolation: {
      escapeValue: false,
    },
    resources: resources,
  });

export default i18n;
