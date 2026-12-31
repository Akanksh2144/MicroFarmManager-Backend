# Setting up the commerce copy

The commerce OS runs apart from the live farm: its own database, server, web project and addresses. Do these steps once, in order, and merge a pull request only at the step that asks for it. Keep keys in GitHub, Vercel, AWS and your password manager. **Never paste them into chat.**

| | Address |
|---|---|
| Panel | `https://commerce.microfarmmanager.com` |
| API | `https://commerce-api.microfarmmanager.com` |

## 1. Database (Supabase)

1. Supabase lets one person run two free projects at a time, across all their organizations. If you already have two, first pause one you don't use: open it, then **Project Settings, General, Pause project**. Never pause the live farm.
2. Create a new **organization** on the Free plan, then a project in it named `commerce`. For the region, choose **South Asia (Mumbai)**. If the list doesn't show it, click **Need a specific region?** below the list. If that link isn't there either, stop: **Asia-Pacific** can put the database in Singapore, and a region can't be changed later. Use a password made only of letters and digits, and save it. Keep **Enable Data API** on and leave the other options as they are. A separate organization keeps this copy's usage from counting against the live farm.
3. Open **Connect** and copy the **Session pooler** address (port 5432). Replace `[YOUR-DATABASE-PASSWORD]`, brackets included, with your password.
4. In GitHub, open the **MicroFarmManager-DB** repo: Settings, Secrets and variables, Actions, **New repository secret**. Name it `COMMERCE_SUPABASE_DB_URL` and paste the address. Leave `SUPABASE_DB_URL` alone: that is the live farm.
5. Merge the database pull requests that go into `commerce`, lowest number first. After each one, the **Deploy commerce migrations** run must turn green. It is green with a "Nothing was deployed" warning if the address wasn't saved yet: save it, open that run and choose **Re-run all jobs**.
6. In Supabase, open the **SQL Editor**, paste this and click **Run**. It gives the server its own password and shows it. Copy the password and save it for step 3. Running it again makes a new password and stops the old one.

   ```sql
   select set_config('setup.password', replace(gen_random_uuid()::text, '-', ''), true);
   do $$ begin
     execute format('alter role mfm_api with password %L', current_setting('setup.password'));
   end $$;
   select current_setting('setup.password') as password;
   ```

7. Under **Authentication, Auth Hooks**, click **Add hook** and choose **Customize Access Token (JWT) Claims hook**. Keep the type **Postgres** and the schema `public`, choose the function `custom_access_token_hook`, and click **Create hook**. Without it, sign-in works but the API can't tell which brand you belong to.
8. Under **Authentication, URL Configuration**, set the Site URL to `https://commerce.microfarmmanager.com` and save. Then click **Add URL**, enter `https://commerce.microfarmmanager.com/**` and save.

Supabase pauses a free database after about a week with little use, and emails you first. To bring it back, open the project and click **Resume project**. You have a year to do that. Before a real brand starts, move this organization to the Pro plan, 25 US dollars a month.

## 2. Address for the API (Cloudflare)

1. In the Cloudflare dashboard, open **Networking, Tunnels**, choose **Create a tunnel** and name it `commerce-api`. Don't edit the live farm's tunnel.
2. The next page shows an install command and waits for a connection. Leave that page: the server connects by itself in step 3. Go back to the list and open `commerce-api`.
3. Under **Overview**, copy the **Tunnel token**, a long text that starts with `eyJ`, and keep it for step 3.
4. Under **Routes**, choose **Add route**, then **Published application**. Enter subdomain `commerce-api`, domain `microfarmmanager.com` and Service URL `http://localhost:8080`.

## 3. Server (AWS)

1. Sign in to AWS, switch to **Asia Pacific (Mumbai)** and open **CloudShell**.
2. Paste this in CloudShell and press Enter. It fetches [setup.sh](../infra/commerce/setup.sh) and [stack.yml](../infra/commerce/stack.yml) and starts the setup:

   ```bash
   curl -fsSO "https://raw.githubusercontent.com/microfarmmanager/MicroFarmManager-Backend/commerce/infra/commerce/{setup.sh,stack.yml}" && bash setup.sh
   ```

   Before the first backend pull request is merged, write `commerce-setup` instead of `commerce` in that address. If this repo is private, upload both files in CloudShell (Actions, Upload file) and run `bash setup.sh`.

3. It shows what it will create and the expected cost, about 1.2 rupees for each hour the server is on, and waits for you to type `yes`. Then it asks for the pooler host and password from step 1 and the token from step 2. If it stops, it says why, and running it again is safe.
4. In GitHub, open the **MicroFarmManager-Backend** repo: Settings, Secrets and variables, Actions, **New repository secret**. Name it `COMMERCE_AWS_ROLE_ARN` and paste the value the script prints. It isn't a password, but this repo's logs are public and a secret stays out of them.
5. Merge the backend pull requests that go into `commerce`, lowest number first. After each one, **Deploy commerce API** must turn green. It starts the new version, checks that it answers, then turns the server off again if it was off before.

### Turning the server on and off

The server costs money only while it is on, so it stays off between tests. It also goes off by itself at 1 am India time every night. While it is off, the panel opens but can't load or save anything.

1. In GitHub, open the **MicroFarmManager-Backend** repo, then **Actions**, **Uptime check**. GitHub takes that name from `main`. On the `commerce` branch it is the switch.
2. Click **Run workflow**, choose the branch `commerce`, choose **on** or **off**, and click the green **Run workflow**.
3. Wait for the run to turn green, which takes about 4 minutes for **on**. `https://commerce-api.microfarmmanager.com/health` then says `healthy`.

Before a real brand starts, the server has to stay on, about 10 US dollars a month. Remove `NightlyOff` and `NightlyOffRole` from `stack.yml`, run `setup.sh` again, then turn the server on.

### After changing `stack.yml`

Run `setup.sh` again. If the server's own settings changed, it also needs a new deploy: in GitHub, open Actions, **Deploy commerce API**, its latest run, and choose **Re-run all jobs**. There is no **Run workflow** button, because GitHub shows it only for workflows that are also on `main`.

## 4. Panel (Vercel)

1. Vercel's website can't create an empty project, so run this in the same CloudShell window. Open the link it shows and approve, then choose the team that has the live web app:

   ```bash
   npx --yes vercel@latest login && npx --yes vercel@latest switch && npx --yes vercel@latest project create microfarm-commerce && npx --yes vercel@latest project update microfarm-commerce --framework nextjs --root-directory apps/web
   ```

   Don't connect the project to GitHub: the workflow deploys it.
2. In Vercel, open the project, then Settings, Environment Variables. Add these for Production and Preview. Supabase shows the first two, ready to copy, under **Connect, Framework**:

   | Name | Value |
   |---|---|
   | `NEXT_PUBLIC_SUPABASE_URL` | The commerce project address, `https://....supabase.co` |
   | `NEXT_PUBLIC_SUPABASE_PUBLISHABLE_KEY` | The commerce project's publishable key |
   | `NEXT_PUBLIC_API_URL` | `https://commerce-api.microfarmmanager.com` |
   | `NEXT_PUBLIC_SITE_URL` | `https://commerce.microfarmmanager.com` |

3. Under Settings, Domains, add `commerce.microfarmmanager.com`, then add the DNS record Vercel shows in Cloudflare with the proxy **off** (grey cloud).
4. Copy the **Project ID** from Settings, General. In GitHub, open the **MicroFarmManager** repo: Settings, Secrets and variables, Actions, **Variables** tab. Add it as `COMMERCE_VERCEL_PROJECT_ID`.
5. Give the deploys their own key. In Vercel, open **Account Settings, Tokens**, name it `commerce-deploy`, and under **Scope** choose your team, then `microfarm-commerce`. Create it and copy it at once, because Vercel shows it only then. In the **MicroFarmManager** repo, add it as the **secret** `COMMERCE_VERCEL_TOKEN`. Leave `VERCEL_TOKEN` alone: that is the live farm, and it can't reach this project.
6. Merge the web pull requests that go into `commerce`, lowest number first. After each one, **Deploy commerce web** must turn green.

Preview pages load, but the API only accepts calls from the main commerce address, so test anything that saves data there.

## 5. Check the wall

Turn the commerce server on first, as in step 3.

1. `https://www.microfarmmanager.com` and `https://api.microfarmmanager.com/health` still work.
2. In GitHub, the live **Deploy migrations** and **Deploy web** workflows have no new runs on `main`.
3. Your live farm login does **not** work on the commerce address. That is correct: create a new one with email and password. Google and Apple sign-in aren't set up on this copy.
4. Use an email address that belongs to someone in the new Supabase organization. Until this copy has its own email sender, Supabase delivers sign-up emails only to them, and at most two an hour. To test with other addresses, turn **Confirm email** off under **Authentication, Sign In / Providers, Email**. Before a real brand signs up, set up an email sender and turn it back on.

## Left empty on purpose

WhatsApp login codes, Razorpay, Stripe, email and push have no keys here, so this copy can't message or charge anyone. Test keys are added when a piece needs them.
