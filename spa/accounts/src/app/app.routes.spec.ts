import { routes } from './app.routes';

/** Every route a person can land on has a title (the shell's `''` and `w/:workspace` are only layouts). */
it('every page has a title', () => {
  const untitled: string[] = [];
  const walk = (list: typeof routes, prefix: string) => {
    for (const route of list) {
      const path = [prefix, route.path].filter(Boolean).join('/');
      if (route.children) walk(route.children, path);
      else if (route.redirectTo === undefined && !route.title) untitled.push(path || '/');
    }
  };
  walk(routes, '');
  expect(untitled).toEqual([]);
});
