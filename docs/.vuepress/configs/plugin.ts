import { searchPlugin } from '@vuepress/plugin-search'
import { googleAnalyticsPlugin } from '@vuepress/plugin-google-analytics'

export const plugin = [
   searchPlugin({
      // exclude v1 route
      isSearchable: (page) => !page.path.match(/^\/v1\/*.*$/),
   }),
   googleAnalyticsPlugin({
      id: 'G-LV6WS6HDKN',
   }),
]