-- The model profile a review runs on (Agentd:Models:Profiles; NULL: the server's Claude). A profile keeps its own agent
-- sessions, so every later turn of the review must run on the same one.
ALTER TABLE agentd.review_sessions ADD COLUMN profile text;
ALTER TABLE agentd.pr_reviews ADD COLUMN profile text;
