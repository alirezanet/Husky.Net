import { defineClientConfig } from '@vuepress/client'
import { version } from './configs/version'

export default defineClientConfig({
   enhance: ({ app }) => {
      app.config.globalProperties.$version = version
   },
})